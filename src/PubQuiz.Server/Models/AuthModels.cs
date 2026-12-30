namespace PubQuiz.Server.Models;

public static class QuizRoles
{
    public const string Host = "Host";
    public const string Screen = "Screen";
    public const string Player = "Player";
    public const string Spectator = "Spectator";
}

public sealed class HttpsOptions
{
    public bool Enabled { get; set; } = true;
    public int Port { get; set; } = 5443;
    public int HttpRedirectPort { get; set; } = 5080;
    public bool RedirectHttpToHttps { get; set; } = true;
    public string CertificatePath { get; set; } = string.Empty;
    public string CertificateKeyPath { get; set; } = string.Empty;
    public string CertificatePassword { get; set; } = string.Empty;
    public int HstsMaxAgeSeconds { get; set; } = 300;
}

public sealed class PubQuizOptions
{
    public string QuizzesDirectory { get; set; } = "quizzes";
    public string StateDirectory { get; set; } = "state";
    public string HostPin { get; set; } = string.Empty;
    public string HostPassword { get; set; } = string.Empty;
    public string HostPasswordHash { get; set; } = string.Empty;
    public string HostTotpSecret { get; set; } = string.Empty;
    public bool AllowScreenPasswordLogin { get; set; } = false;
    public string PublicBaseUrl { get; set; } = string.Empty;
    public string JwtIssuer { get; set; } = "PubQuizEngine";
    public string JwtAudience { get; set; } = "PubQuizClients";
    public string JwtSecret { get; set; } = string.Empty;
    public int LatePacketGraceMs { get; set; } = 450;
    public int MaxLatencyCompensationMs { get; set; } = 500;
    public bool TrustForwardedHeaders { get; set; } = false;
    public HttpsOptions Https { get; set; } = new();
}

public sealed record HostLoginRequest(
    string? Pin = null,
    string? Password = null,
    string? TotpCode = null
)
{
    public string? EffectivePassword => !string.IsNullOrEmpty(Password) ? Password : Pin;
}

public sealed record HostAuthConfigResponse(
    bool TotpRequired,
    bool AllowScreenPasswordLogin
);

public sealed record ScreenPairRequest(
    string? Pin = null,
    string? LaunchToken = null,
    string? Code = null,
    string? Password = null
)
{
    public string? EffectivePassword => !string.IsNullOrEmpty(Password) ? Password : Pin;
}

public sealed record ScreenLaunchLinkResponse(
    string LaunchToken,
    string LaunchUrl,
    DateTimeOffset ExpiresAtUtc
);

public sealed record ScreenPairRequestResponse(
    string RequestId,
    string PairingCode,
    DateTimeOffset ExpiresAtUtc
);

public sealed record ScreenPairApproveRequest(string PairingCode);

public sealed record ScreenPairStatusResponse(
    string Status,
    AuthTokenResponse? Auth = null,
    DateTimeOffset? ExpiresAtUtc = null
);

public sealed record PlayerJoinRequest(
    string JoinCode,
    string TeamName,
    string? AvatarId,
    string? AvatarColor,
    string? ExistingTeamToken
);

public sealed record SpectatorJoinRequest(
    string JoinCode,
    string TeamId
);

public sealed record AuthTokenResponse(
    string Token,
    string Role,
    string? TeamId,
    string? TeamName,
    DateTimeOffset ExpiresAtUtc
);

public sealed record AuthInfoResponse(
    string Role,
    string? TeamId,
    string? TeamName,
    bool IsValid,
    bool TeamExists = true
);
