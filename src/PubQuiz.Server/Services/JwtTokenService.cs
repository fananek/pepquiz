using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using PubQuiz.Server.Models;

namespace PubQuiz.Server.Services;

public sealed class RuntimeSecrets
{
    public string JwtSecret { get; set; } = string.Empty;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HostPasswordHash { get; set; }

    // Legacy field — automatically migrated to HostPasswordHash and removed on load
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HostPin { get; set; }
}

public sealed record HostAuthAttemptResult(
    bool Success,
    bool IsLockedOut,
    int RetryAfterSeconds,
    string? Error
);

public sealed class JwtTokenService
{
    public const int Pbkdf2Iterations = 210_000;
    private const string HashPrefix = "pbkdf2-sha256";
    private const string PairingAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    private readonly PubQuizOptions _options;
    private readonly SymmetricSecurityKey _signingKey;
    private readonly SigningCredentials _signingCredentials;
    private readonly string _hostPasswordHash;
    private readonly byte[]? _totpSecretBytes;

    // Single-use launch tokens (/screen?launch=...)
    private readonly ConcurrentDictionary<string, DateTimeOffset> _screenLaunchTokens = new(StringComparer.Ordinal);

    // TV-style projector device pairing requests (/screen -> /host approves 6-char code)
    private sealed class PendingScreenPair
    {
        public required string RequestId { get; init; }
        public required string PairingCode { get; init; }
        public required DateTimeOffset ExpiresAtUtc { get; init; }
        public AuthTokenResponse? ApprovedAuth { get; set; }
    }

    private readonly ConcurrentDictionary<string, PendingScreenPair> _screenPairings = new(StringComparer.Ordinal);

    // Global host auth lockout + TOTP replay protection
    private readonly object _authLock = new();
    private int _consecutiveHostFailures;
    private DateTimeOffset _lastFailureUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lockedUntilUtc = DateTimeOffset.MinValue;
    private long _lastAcceptedTotpStep = long.MinValue;

    public bool IsTotpEnabled => _totpSecretBytes is { Length: >= 10 };
    public bool AllowScreenPasswordLogin { get; }
    public string PasswordSourceDescription { get; }

    /// <summary>
    /// Non-null ONLY on the very first run when no password was configured anywhere and a strong
    /// random bootstrap password was auto-generated. Never populated on subsequent restarts.
    /// </summary>
    public string? NewlyGeneratedBootstrapPassword { get; }

    public JwtTokenService(IOptions<PubQuizOptions> options, IHostEnvironment env)
    {
        _options = options.Value;
        var envDataDir = Environment.GetEnvironmentVariable("QUIZ_DATA_DIR");
        var stateDir = !string.IsNullOrWhiteSpace(envDataDir)
            ? Path.GetFullPath(Path.Combine(envDataDir, "state"))
            : ResolvePath(env.ContentRootPath, _options.StateDirectory);
        Directory.CreateDirectory(stateDir);

        var secretsFile = Path.Combine(stateDir, "runtime-secrets.json");
        var (persisted, generatedBootstrapPassword) = LoadOrCreateSecrets(secretsFile);

        var envJwt = Environment.GetEnvironmentVariable("QUIZ_JWT_SECRET");
        var effectiveSecret = !string.IsNullOrWhiteSpace(envJwt) ? envJwt
            : !string.IsNullOrWhiteSpace(_options.JwtSecret) ? _options.JwtSecret
            : persisted.JwtSecret;

        // Password precedence:
        // 1) Pre-hashed PBKDF2-SHA256 (QUIZ_HOST_PASSWORD_HASH / PubQuiz:HostPasswordHash)
        // 2) Plaintext strong password (QUIZ_HOST_PASSWORD / PubQuiz:HostPassword)
        // 3) Legacy PIN/password (QUIZ_HOST_PIN / PubQuiz:HostPin)
        // 4) Persisted hash in state/runtime-secrets.json (auto-generated 16-char password on first boot)
        var envHash = Environment.GetEnvironmentVariable("QUIZ_HOST_PASSWORD_HASH")?.Trim();
        var optHash = _options.HostPasswordHash?.Trim();
        var configuredHash = !string.IsNullOrWhiteSpace(envHash) ? envHash : optHash;

        var envPassword = Environment.GetEnvironmentVariable("QUIZ_HOST_PASSWORD")?.Trim();
        var optPassword = _options.HostPassword?.Trim();
        var configuredPassword = !string.IsNullOrWhiteSpace(envPassword) ? envPassword : optPassword;

        var envPin = Environment.GetEnvironmentVariable("QUIZ_HOST_PIN")?.Trim();
        var optPin = _options.HostPin?.Trim();
        var configuredLegacyPin = !string.IsNullOrWhiteSpace(envPin) ? envPin : optPin;

        if (!string.IsNullOrWhiteSpace(configuredHash))
        {
            if (!IsValidPasswordHashFormat(configuredHash))
                throw new InvalidOperationException(
                    "Invalid QUIZ_HOST_PASSWORD_HASH format. Generate a valid hash with: dotnet run --project src/PubQuiz.Server -- --hash-password");

            _hostPasswordHash = configuredHash;
            PasswordSourceDescription = "PBKDF2 hash (konfigurace)";
        }
        else if (!string.IsNullOrWhiteSpace(configuredPassword))
        {
            _hostPasswordHash = HashPassword(configuredPassword);
            PasswordSourceDescription = "heslo (konfigurace)";
        }
        else if (!string.IsNullOrWhiteSpace(configuredLegacyPin))
        {
            _hostPasswordHash = HashPassword(configuredLegacyPin);
            PasswordSourceDescription = "heslo/PIN (konfigurace)";
        }
        else
        {
            _hostPasswordHash = persisted.HostPasswordHash!;
            NewlyGeneratedBootstrapPassword = generatedBootstrapPassword;
            PasswordSourceDescription = generatedBootstrapPassword is not null
                ? "nově vygenerováno (uložen pouze PBKDF2 hash)"
                : "PBKDF2 hash (state/runtime-secrets.json)";
        }

        // Optional TOTP 2FA (RFC 6238)
        var envTotp = Environment.GetEnvironmentVariable("QUIZ_HOST_TOTP_SECRET")?.Trim();
        var configuredTotp = !string.IsNullOrWhiteSpace(envTotp) ? envTotp : _options.HostTotpSecret?.Trim();
        if (!string.IsNullOrWhiteSpace(configuredTotp))
        {
            var decoded = DecodeBase32(configuredTotp);
            if (decoded.Length < 10)
                throw new InvalidOperationException(
                    "Invalid QUIZ_HOST_TOTP_SECRET (must be a valid Base32 secret of at least 80 bits). Generate one with: dotnet run --project src/PubQuiz.Server -- --generate-totp");
            _totpSecretBytes = decoded;
        }

        var envAllowScreenPw = Environment.GetEnvironmentVariable("QUIZ_ALLOW_SCREEN_PASSWORD_LOGIN");
        AllowScreenPasswordLogin = !string.IsNullOrWhiteSpace(envAllowScreenPw)
            ? string.Equals(envAllowScreenPw.Trim(), "true", StringComparison.OrdinalIgnoreCase)
            : _options.AllowScreenPasswordLogin;

        var keyBytes = Encoding.UTF8.GetBytes(effectiveSecret);
        if (keyBytes.Length < 32)
            keyBytes = SHA256.HashData(keyBytes);

        _signingKey = new SymmetricSecurityKey(keyBytes);
        _signingCredentials = new SigningCredentials(_signingKey, SecurityAlgorithms.HmacSha256);
    }

    public TokenValidationParameters GetValidationParameters() => new()
    {
        ValidateIssuer = true,
        ValidIssuer = _options.JwtIssuer,
        ValidateAudience = true,
        ValidAudience = _options.JwtAudience,
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = _signingKey,
        ValidateLifetime = true,
        ClockSkew = TimeSpan.FromMinutes(1),
        RoleClaimType = ClaimTypes.Role
    };

    public (string Token, DateTimeOffset ExpiresAtUtc) IssueToken(string role, string? teamId = null, string? teamName = null)
    {
        var now = DateTimeOffset.UtcNow;
        var expires = now.AddHours(24);

        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, teamId ?? role.ToLowerInvariant()),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")),
            new(ClaimTypes.Role, role)
        };

        if (!string.IsNullOrWhiteSpace(teamId))
            claims.Add(new Claim("teamId", teamId));
        if (!string.IsNullOrWhiteSpace(teamName))
            claims.Add(new Claim("teamName", teamName));

        var descriptor = new JwtSecurityToken(
            issuer: _options.JwtIssuer,
            audience: _options.JwtAudience,
            claims: claims,
            notBefore: now.UtcDateTime,
            expires: expires.UtcDateTime,
            signingCredentials: _signingCredentials
        );

        var token = new JwtSecurityTokenHandler().WriteToken(descriptor);
        return (token, expires);
    }

    public ClaimsPrincipal? ValidateToken(string token)
    {
        try
        {
            var handler = new JwtSecurityTokenHandler();
            return handler.ValidateToken(token, GetValidationParameters(), out _);
        }
        catch
        {
            return null;
        }
    }

    // --- Password Hashing (PBKDF2-SHA256) ---

    public static string HashPassword(string password, int iterations = Pbkdf2Iterations)
    {
        if (string.IsNullOrEmpty(password))
            throw new ArgumentException("Password must not be empty.", nameof(password));

        var salt = RandomNumberGenerator.GetBytes(16);
        var subkey = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            salt,
            iterations,
            HashAlgorithmName.SHA256,
            32);

        return $"{HashPrefix}${iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(subkey)}";
    }

    public static bool IsValidPasswordHashFormat(string? encodedHash)
    {
        if (string.IsNullOrWhiteSpace(encodedHash))
            return false;

        var parts = encodedHash.Trim().Split('$');
        if (parts.Length != 4 || !string.Equals(parts[0], HashPrefix, StringComparison.Ordinal))
            return false;

        if (!int.TryParse(parts[1], out var iterations) || iterations < 10_000 || iterations > 2_000_000)
            return false;

        try
        {
            var salt = Convert.FromBase64String(parts[2]);
            var key = Convert.FromBase64String(parts[3]);
            return salt.Length >= 16 && key.Length == 32;
        }
        catch
        {
            return false;
        }
    }

    public static bool VerifyPasswordHash(string? candidate, string? encodedHash)
    {
        if (string.IsNullOrEmpty(candidate) || !IsValidPasswordHashFormat(encodedHash))
            return false;

        var parts = encodedHash!.Trim().Split('$');
        var iterations = int.Parse(parts[1]);
        var salt = Convert.FromBase64String(parts[2]);
        var expectedKey = Convert.FromBase64String(parts[3]);

        var actualKey = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(candidate),
            salt,
            iterations,
            HashAlgorithmName.SHA256,
            expectedKey.Length);

        return CryptographicOperations.FixedTimeEquals(actualKey, expectedKey);
    }

    public static string GenerateStrongPassword()
    {
        // 16 unambiguous base32 characters formatted as XXXX-XXXX-XXXX-XXXX (~80 bits of entropy)
        var chars = new char[19];
        var idx = 0;
        for (var group = 0; group < 4; group++)
        {
            if (group > 0)
                chars[idx++] = '-';
            for (var c = 0; c < 4; c++)
                chars[idx++] = PairingAlphabet[RandomNumberGenerator.GetInt32(PairingAlphabet.Length)];
        }
        return new string(chars);
    }

    public bool VerifyHostPassword(string? password)
    {
        if (string.IsNullOrWhiteSpace(password))
            return false;

        return VerifyPasswordHash(password.Trim(), _hostPasswordHash);
    }

    /// <summary>Backward-compatible alias for VerifyHostPassword.</summary>
    public bool VerifyHostPin(string? pin) => VerifyHostPassword(pin);

    // --- RFC 6238 TOTP 2FA ---

    public static string GenerateTotpSecret(int numBytes = 20)
    {
        var bytes = RandomNumberGenerator.GetBytes(numBytes);
        return EncodeBase32(bytes);
    }

    public static string BuildTotpProvisioningUri(
        string base32Secret,
        string accountLabel = "Moderator",
        string issuer = "PubQuiz")
    {
        var cleanSecret = base32Secret.Replace(" ", "").Replace("-", "").Trim().ToUpperInvariant();
        return $"otpauth://totp/{Uri.EscapeDataString(issuer)}:{Uri.EscapeDataString(accountLabel)}?secret={cleanSecret}&issuer={Uri.EscapeDataString(issuer)}&algorithm=SHA1&digits=6&period=30";
    }

    public static string ComputeTotpCode(byte[] secretBytes, long timeStep)
    {
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, timeStep);

        Span<byte> hash = stackalloc byte[20];
        HMACSHA1.HashData(secretBytes, counter, hash);

        var offset = hash[19] & 0x0F;
        var binary =
            ((hash[offset] & 0x7F) << 24) |
            ((hash[offset + 1] & 0xFF) << 16) |
            ((hash[offset + 2] & 0xFF) << 8) |
            (hash[offset + 3] & 0xFF);

        var otp = binary % 1_000_000;
        return otp.ToString("D6");
    }

    public bool VerifyTotpCode(string? code, DateTimeOffset? nowUtc = null)
    {
        if (!IsTotpEnabled)
            return true;

        if (string.IsNullOrWhiteSpace(code))
            return false;

        var cleaned = code.Replace(" ", "").Replace("-", "").Trim();
        if (cleaned.Length != 6 || !cleaned.All(char.IsAsciiDigit))
            return false;

        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var currentStep = now.ToUnixTimeSeconds() / 30;
        var actualBytes = Encoding.ASCII.GetBytes(cleaned);

        lock (_authLock)
        {
            for (var delta = -1L; delta <= 1L; delta++)
            {
                var step = currentStep + delta;
                if (step <= _lastAcceptedTotpStep)
                    continue;

                var expectedBytes = Encoding.ASCII.GetBytes(ComputeTotpCode(_totpSecretBytes!, step));
                if (CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes))
                {
                    _lastAcceptedTotpStep = step;
                    return true;
                }
            }
        }

        return false;
    }

    // --- Full Host Authentication with Global Brute-Force Backoff ---

    public HostAuthAttemptResult AuthenticateHost(
        string? password,
        string? totpCode = null,
        DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;

        lock (_authLock)
        {
            if (now < _lockedUntilUtc)
            {
                var retryAfter = Math.Max(1, (int)Math.Ceiling((_lockedUntilUtc - now).TotalSeconds));
                return new HostAuthAttemptResult(
                    false,
                    true,
                    retryAfter,
                    $"Příliš mnoho neúspěšných pokusů o přihlášení. Zkuste to znovu za {retryAfter} s.");
            }
        }

        var passwordOk = VerifyHostPassword(password);
        var totpOk = passwordOk && VerifyTotpCode(totpCode, now);

        if (passwordOk && totpOk)
        {
            lock (_authLock)
            {
                _consecutiveHostFailures = 0;
                _lockedUntilUtc = DateTimeOffset.MinValue;
            }
            return new HostAuthAttemptResult(true, false, 0, null);
        }

        int retrySec;
        bool triggeredLockout;
        lock (_authLock)
        {
            // Decay failure streak after 15 minutes of quiet
            if (now - _lastFailureUtc > TimeSpan.FromMinutes(15))
                _consecutiveHostFailures = 0;

            _consecutiveHostFailures++;
            _lastFailureUtc = now;

            retrySec = _consecutiveHostFailures switch
            {
                < 5 => 0,
                <= 7 => 15,
                <= 9 => 60,
                _ => 300
            };

            triggeredLockout = retrySec > 0;
            if (triggeredLockout)
                _lockedUntilUtc = now.AddSeconds(retrySec);
        }

        if (triggeredLockout)
        {
            return new HostAuthAttemptResult(
                false,
                true,
                retrySec,
                $"Příliš mnoho neúspěšných pokusů o přihlášení. Přihlášení je dočasně uzamčeno na {retrySec} s.");
        }

        var errorMsg = IsTotpEnabled
            ? "Nesprávné heslo moderátora nebo 6místný kód (2FA)."
            : "Nesprávné heslo moderátora.";

        return new HostAuthAttemptResult(false, false, 0, errorMsg);
    }

    // --- Single-use Screen Launch Links (/screen?launch=...) ---

    /// <summary>
    /// Creates a cryptographically random, single-use, short-lived launch token so an authenticated Host
    /// can open /screen on another computer/TV without typing or exposing the Host password.
    /// </summary>
    public (string LaunchToken, DateTimeOffset ExpiresAtUtc) CreateScreenLaunchToken(TimeSpan? ttl = null)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var kv in _screenLaunchTokens)
        {
            if (kv.Value <= now)
                _screenLaunchTokens.TryRemove(kv.Key, out _);
        }

        if (_screenLaunchTokens.Count >= 32)
        {
            var oldest = _screenLaunchTokens.OrderBy(kv => kv.Value).FirstOrDefault();
            if (!string.IsNullOrEmpty(oldest.Key))
                _screenLaunchTokens.TryRemove(oldest.Key, out _);
        }

        var token = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(24));
        var expires = now.Add(ttl ?? TimeSpan.FromMinutes(5));
        _screenLaunchTokens[token] = expires;
        return (token, expires);
    }

    /// <summary>
    /// Atomically consumes a one-time screen launch token. Returns true only once before expiration.
    /// </summary>
    public bool ConsumeScreenLaunchToken(string? launchToken)
    {
        if (string.IsNullOrWhiteSpace(launchToken))
            return false;

        var trimmed = launchToken.Trim();
        return _screenLaunchTokens.TryRemove(trimmed, out var expiresAtUtc)
            && expiresAtUtc > DateTimeOffset.UtcNow;
    }

    // --- TV-Style Device Pairing for /screen (No Host Password on Projector!) ---

    public ScreenPairRequestResponse CreateScreenPairingRequest(TimeSpan? ttl = null)
    {
        var now = DateTimeOffset.UtcNow;
        CleanupExpiredPairings(now);

        if (_screenPairings.Count >= 24)
        {
            var oldest = _screenPairings.Values.OrderBy(p => p.ExpiresAtUtc).FirstOrDefault();
            if (oldest is not null)
                _screenPairings.TryRemove(oldest.RequestId, out _);
        }

        var requestId = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(24));
        var existingCodes = _screenPairings.Values.Select(p => p.PairingCode).ToHashSet(StringComparer.Ordinal);
        string pairingCode;
        do
        {
            pairingCode = GeneratePairingCode(6);
        } while (existingCodes.Contains(pairingCode));

        var expires = now.Add(ttl ?? TimeSpan.FromMinutes(5));
        var entry = new PendingScreenPair
        {
            RequestId = requestId,
            PairingCode = pairingCode,
            ExpiresAtUtc = expires
        };
        _screenPairings[requestId] = entry;
        return new ScreenPairRequestResponse(requestId, pairingCode, expires);
    }

    public (bool Success, string? Error) ApproveScreenPairingRequest(string? rawPairingCode)
    {
        var now = DateTimeOffset.UtcNow;
        CleanupExpiredPairings(now);

        if (string.IsNullOrWhiteSpace(rawPairingCode))
            return (false, "Zadejte 6znakový párovací kód z projektoru.");

        var normalized = rawPairingCode.Replace("-", "").Replace(" ", "").Trim().ToUpperInvariant();
        if (normalized.Length != 6)
            return (false, "Párovací kód projektoru musí mít 6 znaků.");

        var target = _screenPairings.Values.FirstOrDefault(p =>
            p.ExpiresAtUtc > now &&
            p.ApprovedAuth is null &&
            string.Equals(p.PairingCode, normalized, StringComparison.Ordinal));

        if (target is null)
            return (false, "Párovací kód nebyl nalezen nebo již vypršel. Obnovte kód na projektoru.");

        var (jwt, expires) = IssueToken(QuizRoles.Screen);
        target.ApprovedAuth = new AuthTokenResponse(jwt, QuizRoles.Screen, null, null, expires);
        return (true, null);
    }

    public ScreenPairStatusResponse PollScreenPairingStatus(string? requestId)
    {
        var now = DateTimeOffset.UtcNow;
        if (string.IsNullOrWhiteSpace(requestId))
            return new ScreenPairStatusResponse("expired");

        if (!_screenPairings.TryGetValue(requestId.Trim(), out var entry))
            return new ScreenPairStatusResponse("expired");

        if (entry.ExpiresAtUtc <= now)
        {
            _screenPairings.TryRemove(entry.RequestId, out _);
            return new ScreenPairStatusResponse("expired");
        }

        if (entry.ApprovedAuth is not null)
        {
            // Atomically consume so the Screen JWT is handed out strictly once
            if (_screenPairings.TryRemove(entry.RequestId, out var consumed) && consumed.ApprovedAuth is not null)
                return new ScreenPairStatusResponse("approved", consumed.ApprovedAuth, consumed.ExpiresAtUtc);

            return new ScreenPairStatusResponse("expired");
        }

        return new ScreenPairStatusResponse("pending", null, entry.ExpiresAtUtc);
    }

    private void CleanupExpiredPairings(DateTimeOffset now)
    {
        foreach (var kv in _screenPairings)
        {
            if (kv.Value.ExpiresAtUtc <= now)
                _screenPairings.TryRemove(kv.Key, out _);
        }
    }

    private static string GeneratePairingCode(int length)
    {
        var chars = new char[length];
        for (var i = 0; i < length; i++)
            chars[i] = PairingAlphabet[RandomNumberGenerator.GetInt32(PairingAlphabet.Length)];
        return new string(chars);
    }

    // --- Base32 RFC 4648 Helpers ---

    public static string EncodeBase32(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return string.Empty;
        var sb = new StringBuilder((data.Length * 8 + 4) / 5);
        var buffer = 0;
        var bitsLeft = 0;

        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bitsLeft += 8;
            while (bitsLeft >= 5)
            {
                bitsLeft -= 5;
                sb.Append(Base32Alphabet[(buffer >> bitsLeft) & 0x1F]);
            }
        }

        if (bitsLeft > 0)
            sb.Append(Base32Alphabet[(buffer << (5 - bitsLeft)) & 0x1F]);

        return sb.ToString();
    }

    public static byte[] DecodeBase32(string input)
    {
        var cleaned = input.Replace(" ", "").Replace("-", "").Trim().TrimEnd('=').ToUpperInvariant();
        if (cleaned.Length == 0)
            return [];

        var output = new List<byte>(cleaned.Length * 5 / 8);
        var buffer = 0;
        var bitsLeft = 0;

        foreach (var ch in cleaned)
        {
            var val = Base32Alphabet.IndexOf(ch);
            if (val < 0)
                return [];

            buffer = (buffer << 5) | val;
            bitsLeft += 5;
            if (bitsLeft >= 8)
            {
                bitsLeft -= 8;
                output.Add((byte)((buffer >> bitsLeft) & 0xFF));
            }
        }

        return [.. output];
    }

    // --- Secrets Persistence & Migration ---

    private static (RuntimeSecrets Secrets, string? GeneratedBootstrapPassword) LoadOrCreateSecrets(string secretsFile)
    {
        if (File.Exists(secretsFile))
        {
            try
            {
                var existing = JsonSerializer.Deserialize<RuntimeSecrets>(File.ReadAllText(secretsFile));
                if (existing is not null && !string.IsNullOrWhiteSpace(existing.JwtSecret))
                {
                    if (IsValidPasswordHashFormat(existing.HostPasswordHash))
                    {
                        // Strip any leftover plaintext HostPin from older versions
                        if (!string.IsNullOrEmpty(existing.HostPin))
                        {
                            existing.HostPin = null;
                            SaveSecretsFile(secretsFile, existing);
                        }
                        return (existing, null);
                    }

                    // Migrate legacy plaintext HostPin -> PBKDF2 hash and remove plaintext on disk
                    if (!string.IsNullOrWhiteSpace(existing.HostPin))
                    {
                        existing.HostPasswordHash = HashPassword(existing.HostPin.Trim());
                        existing.HostPin = null;
                        SaveSecretsFile(secretsFile, existing);
                        return (existing, null);
                    }
                }
            }
            catch
            {
                // Regenerate if corrupt
            }
        }

        var generatedPassword = GenerateStrongPassword();
        var secrets = new RuntimeSecrets
        {
            JwtSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48)),
            HostPasswordHash = HashPassword(generatedPassword),
            HostPin = null
        };

        SaveSecretsFile(secretsFile, secrets);
        return (secrets, generatedPassword);
    }

    private static void SaveSecretsFile(string secretsFile, RuntimeSecrets secrets)
    {
        var json = JsonSerializer.Serialize(secrets, new JsonSerializerOptions { WriteIndented = true });
        LocalTlsCertificateService.WriteSecretFile(secretsFile, Encoding.UTF8.GetBytes(json));
    }

    public static string ResolvePath(string contentRoot, string configuredPath)
    {
        if (Path.IsPathRooted(configuredPath))
            return configuredPath;

        var candidate = Path.GetFullPath(Path.Combine(contentRoot, configuredPath));
        if (Directory.Exists(candidate))
            return candidate;

        var repoRootCandidate = Path.GetFullPath(Path.Combine(contentRoot, "..", "..", configuredPath));
        if (Directory.Exists(repoRootCandidate))
            return repoRootCandidate;

        var repoQuizzes = Path.GetFullPath(Path.Combine(contentRoot, "..", "..", "quizzes"));
        if (Directory.Exists(repoQuizzes))
            return repoRootCandidate;

        return candidate;
    }
}
