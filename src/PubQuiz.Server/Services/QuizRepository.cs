using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using PubQuiz.Server.Models;

namespace PubQuiz.Server.Services;

public sealed partial class QuizRepository
{
    private static readonly JsonSerializerOptions ReadJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private static readonly JsonSerializerOptions WriteJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly HashSet<string> AllowedMediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".svg", ".gif",
        ".mp3", ".wav", ".ogg", ".m4a",
        ".mp4", ".webm", ".vtt"
    };

    private static readonly HashSet<string> PreCompressedMediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".gif",
        ".mp3", ".ogg", ".m4a", ".mp4", ".webm"
    };

    private const int MaxImportArchiveEntries = 300;
    private const long MaxImportJsonEntryBytes = 5L * 1024 * 1024;
    private const long MaxImportMediaFileBytes = 50L * 1024 * 1024;
    private const long MaxImportTotalBytes = 250L * 1024 * 1024;

    private readonly string _quizzesRoot;
    private readonly ILogger<QuizRepository> _logger;

    public QuizRepository(IOptions<PubQuizOptions> options, IHostEnvironment env, ILogger<QuizRepository> logger)
    {
        _logger = logger;
        var envDataDir = Environment.GetEnvironmentVariable("QUIZ_DATA_DIR");
        _quizzesRoot = !string.IsNullOrWhiteSpace(envDataDir)
            ? Path.GetFullPath(Path.Combine(envDataDir, "quizzes"))
            : JwtTokenService.ResolvePath(env.ContentRootPath, options.Value.QuizzesDirectory);

        Directory.CreateDirectory(_quizzesRoot);
    }

    public string QuizzesRoot => _quizzesRoot;

    public List<QuizSummaryDto> ListQuizzes()
    {
        var summaries = new List<QuizSummaryDto>();
        if (!Directory.Exists(_quizzesRoot))
            return summaries;

        foreach (var dir in Directory.GetDirectories(_quizzesRoot).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            var dirName = Path.GetFileName(dir);
            if (string.IsNullOrEmpty(dirName) || dirName.StartsWith('.'))
                continue;

            var quizJsonPath = Path.Combine(dir, "quiz.json");
            if (!File.Exists(quizJsonPath))
                continue;

            try
            {
                var quiz = LoadRawQuiz(dir);
                if (quiz is null) continue;

                var languages = DiscoverLanguages(dir, quiz.DefaultLanguage);
                var questionCount = quiz.Rounds.Sum(r => r.Questions.Count);
                summaries.Add(new QuizSummaryDto(
                    quiz.Id,
                    quiz.Title,
                    quiz.Description,
                    quiz.Rounds.Count,
                    questionCount,
                    quiz.DefaultLanguage,
                    languages,
                    quiz.Settings.JokerMode,
                    quiz.Settings.JokerCount,
                    quiz.Settings.AutoStartTimer
                ));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to read quiz package in {Directory}", dir);
            }
        }

        return summaries;
    }

    public QuizPackage? LoadQuiz(string quizId, string? language = null)
    {
        if (!IsSafeSegment(quizId))
            return null;

        var dir = Path.Combine(_quizzesRoot, quizId);
        if (!Directory.Exists(dir))
            return null;

        var quiz = LoadRawQuiz(dir);
        if (quiz is null)
            return null;

        quiz.AvailableLanguages = DiscoverLanguages(dir, quiz.DefaultLanguage);

        if (!string.IsNullOrWhiteSpace(language) &&
            !string.Equals(language, quiz.DefaultLanguage, StringComparison.OrdinalIgnoreCase) &&
            IsSafeSegment(language))
        {
            var translationPath = Path.Combine(dir, "translations", $"{language}.json");
            if (File.Exists(translationPath))
            {
                try
                {
                    var translation = JsonSerializer.Deserialize<QuizTranslation>(
                        File.ReadAllText(translationPath), ReadJsonOptions);
                    if (translation is not null)
                        ApplyTranslation(quiz, translation);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to apply translation {Lang} to quiz {QuizId}", language, quizId);
                }
            }
        }

        return quiz;
    }

    public QuizDesignerDetailDto? LoadDesignerDetail(string quizId)
    {
        if (!IsSafeSegment(quizId))
            return null;

        var dir = Path.Combine(_quizzesRoot, quizId);
        if (!Directory.Exists(dir))
            return null;

        var quiz = LoadRawQuiz(dir);
        if (quiz is null)
            return null;

        quiz.AvailableLanguages = DiscoverLanguages(dir, quiz.DefaultLanguage);
        var mediaFiles = ListMediaFiles(quizId);
        var translations = new Dictionary<string, QuizTranslation>(StringComparer.OrdinalIgnoreCase);

        var transDir = Path.Combine(dir, "translations");
        if (Directory.Exists(transDir))
        {
            foreach (var file in Directory.GetFiles(transDir, "*.json"))
            {
                var lang = Path.GetFileNameWithoutExtension(file);
                try
                {
                    var tr = JsonSerializer.Deserialize<QuizTranslation>(File.ReadAllText(file), ReadJsonOptions);
                    if (tr is not null)
                    {
                        tr.Language = lang;
                        translations[lang] = tr;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed reading translation {File}", file);
                }
            }
        }

        return new QuizDesignerDetailDto(quiz, mediaFiles, translations);
    }

    public (bool Success, string? Error, QuizPackage? Saved) SaveQuiz(QuizPackage quiz)
    {
        var (valid, validationError, slug) = ValidateAndNormalizeQuiz(quiz);
        if (!valid)
            return (false, validationError, null);

        var dir = Path.Combine(_quizzesRoot, slug);
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(dir, "media"));

        var targetPath = Path.Combine(dir, "quiz.json");
        var tempPath = targetPath + ".tmp";
        File.WriteAllText(tempPath, JsonSerializer.Serialize(quiz, WriteJsonOptions));
        File.Move(tempPath, targetPath, overwrite: true);

        quiz.AvailableLanguages = DiscoverLanguages(dir, quiz.DefaultLanguage);
        return (true, null, quiz);
    }

    private static (bool Success, string? Error, string Slug) ValidateAndNormalizeQuiz(QuizPackage quiz)
    {
        var slug = NormalizeSlug(quiz.Id);
        if (string.IsNullOrWhiteSpace(slug) || slug == "schema")
            return (false, "Neplatné ID kvízu. Použijte malá písmena, číslice a pomlčky (např. muj-kviz-01).", string.Empty);

        if (string.IsNullOrWhiteSpace(quiz.Title))
            return (false, "Název kvízu nemůže být prázdný.", string.Empty);

        if (quiz.Rounds is null || quiz.Rounds.Count == 0)
            return (false, "Kvíz musí obsahovat alespoň jedno kolo.", string.Empty);
        if (quiz.Rounds.Count > 50)
            return (false, "Kvíz může obsahovat maximálně 50 kol.", string.Empty);

        var seenQuestionIds = new HashSet<string>(StringComparer.Ordinal);
        for (var rIdx = 0; rIdx < quiz.Rounds.Count; rIdx++)
        {
            var round = quiz.Rounds[rIdx];
            round.RoundNumber = rIdx + 1;
            if (string.IsNullOrWhiteSpace(round.Title))
                return (false, $"Kolo {round.RoundNumber} nemá vyplněný název.", string.Empty);
            if (round.Questions is null || round.Questions.Count == 0)
                return (false, $"Kolo {round.RoundNumber} musí obsahovat alespoň jednu otázku.", string.Empty);
            if (round.Questions.Count > 200)
                return (false, $"Kolo {round.RoundNumber} může obsahovat maximálně 200 otázek.", string.Empty);

            for (var qIdx = 0; qIdx < round.Questions.Count; qIdx++)
            {
                var q = round.Questions[qIdx];
                if (string.IsNullOrWhiteSpace(q.Id))
                    q.Id = $"r{round.RoundNumber}-q{qIdx + 1}";
                if (!seenQuestionIds.Add(q.Id))
                    q.Id = $"r{round.RoundNumber}-q{qIdx + 1}-{Guid.NewGuid().ToString("N")[..4]}";
                if (string.IsNullOrWhiteSpace(q.Text))
                    return (false, $"Otázka {qIdx + 1} v kole {round.RoundNumber} nemá text.", string.Empty);

                if (q.Media is not null)
                {
                    if (!IsSafeMediaReference(q.Media.Src, q.Media.Type))
                        return (false, $"Otázka '{q.Text}' má nepovolenou URL nebo cestu k médiu (povoleny jsou relativní cesty, http/https a YouTube ID).", string.Empty);
                    if (!string.IsNullOrWhiteSpace(q.Media.CaptionsSrc) && !IsSafeMediaReference(q.Media.CaptionsSrc, "captions"))
                        return (false, $"Otázka '{q.Text}' má nepovolenou cestu k titulkům.", string.Empty);
                }

                if (q.Type == QuestionType.MultipleChoice)
                {
                    var cleanOpts = (q.Options ?? []).Where(o => !string.IsNullOrWhiteSpace(o)).Select(o => o.Trim()).ToList();
                    if (cleanOpts.Count < 2)
                        return (false, $"Otázka '{q.Text}' musí mít alespoň 2 možnosti.", string.Empty);
                    q.Options = cleanOpts;
                    if (string.IsNullOrWhiteSpace(q.CorrectAnswer) || !cleanOpts.Contains(q.CorrectAnswer))
                        q.CorrectAnswer = cleanOpts[0];
                }
                else if (q.Type == QuestionType.Ordering)
                {
                    var cleanOrder = q.GetEffectiveCorrectOrder().Where(o => !string.IsNullOrWhiteSpace(o)).Select(o => o.Trim()).ToList();
                    if (cleanOrder.Count < 2)
                        return (false, $"Řadicí otázka '{q.Text}' musí mít alespoň 2 položky.", string.Empty);
                    q.Options = cleanOrder;
                    q.CorrectOrder = cleanOrder;
                    if (string.IsNullOrWhiteSpace(q.CorrectAnswer))
                        q.CorrectAnswer = string.Join(" → ", cleanOrder);
                }
                else if (q.Type == QuestionType.TextInput)
                {
                    if (string.IsNullOrWhiteSpace(q.CorrectAnswer) && (q.AcceptedAnswers is null || q.AcceptedAnswers.Count == 0))
                        return (false, $"Otevřená otázka '{q.Text}' musí mít vyplněnou správnou odpověď.", string.Empty);
                }
            }
        }

        quiz.Id = slug;
        if (string.IsNullOrWhiteSpace(quiz.DefaultLanguage))
            quiz.DefaultLanguage = "cs";

        quiz.BonusTasks ??= [];
        if (quiz.BonusTasks.Count > 30)
            return (false, "Kvíz může obsahovat maximálně 30 bonusových úkolů.", string.Empty);

        var seenTaskIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var tIdx = 0; tIdx < quiz.BonusTasks.Count; tIdx++)
        {
            var task = quiz.BonusTasks[tIdx];
            if (string.IsNullOrWhiteSpace(task.Title))
                return (false, $"Bonusový úkol #{tIdx + 1} nemá vyplněný název.", string.Empty);

            task.Title = task.Title.Trim();
            task.Description = string.IsNullOrWhiteSpace(task.Description) ? null : task.Description.Trim();
            task.Points = Math.Clamp(task.Points, 0, 100_000);
            task.MaxCompletionsPerTeam = Math.Clamp(task.MaxCompletionsPerTeam, 1, 50);

            var cleanTaskId = NormalizeSlug(task.Id);
            if (string.IsNullOrWhiteSpace(cleanTaskId))
                cleanTaskId = $"task-{tIdx + 1}";
            if (!seenTaskIds.Add(cleanTaskId))
                cleanTaskId = $"{cleanTaskId}-{Guid.NewGuid().ToString("N")[..4]}";
            task.Id = cleanTaskId;
        }

        return (true, null, slug);
    }

    public (bool Success, string? Error) DeleteQuiz(string quizId)
    {
        if (!IsSafeSegment(quizId) || quizId == "schema")
            return (false, "Neplatné ID kvízu.");

        var dir = Path.Combine(_quizzesRoot, quizId);
        if (!Directory.Exists(dir))
            return (false, "Kvíz nebyl nalezen.");

        Directory.Delete(dir, recursive: true);
        return (true, null);
    }

    public (bool Success, string? Error, QuizPackage? Copy) DuplicateQuiz(string sourceId, string newId, string newTitle)
    {
        if (!IsSafeSegment(sourceId))
            return (false, "Neplatné zdrojové ID.", null);

        var slug = NormalizeSlug(newId);
        if (string.IsNullOrWhiteSpace(slug) || slug == "schema")
            return (false, "Neplatné nové ID kvízu.", null);

        var sourceDir = Path.Combine(_quizzesRoot, sourceId);
        var targetDir = Path.Combine(_quizzesRoot, slug);
        if (!Directory.Exists(sourceDir))
            return (false, "Zdrojový kvíz nebyl nalezen.", null);
        if (Directory.Exists(targetDir))
            return (false, $"Kvíz s ID '{slug}' již existuje.", null);

        var sourceQuiz = LoadRawQuiz(sourceDir);
        if (sourceQuiz is null)
            return (false, "Nepodařilo se načíst zdrojový kvíz.", null);

        CopyDirectoryRecursive(sourceDir, targetDir);
        sourceQuiz.Id = slug;
        if (!string.IsNullOrWhiteSpace(newTitle))
            sourceQuiz.Title = newTitle.Trim();

        var saved = SaveQuiz(sourceQuiz);
        return saved;
    }

    public async Task<(bool Success, string? Error, Stream? PackageStream, string? FileName)> ExportQuizPackageAsync(string quizId)
    {
        if (!IsSafeSegment(quizId) || quizId == "schema")
            return (false, "Neplatné ID kvízu.", null, null);

        var dir = Path.Combine(_quizzesRoot, quizId);
        if (!Directory.Exists(dir))
            return (false, "Kvíz nebyl nalezen.", null, null);

        var quiz = LoadRawQuiz(dir);
        if (quiz is null)
            return (false, "Nepodařilo se načíst soubor quiz.json.", null, null);

        var tempZipPath = Path.Combine(Path.GetTempPath(), $"pubquiz-export-{Guid.NewGuid():N}.zip");
        try
        {
            await using (var createStream = new FileStream(tempZipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
            using (var archive = new ZipArchive(createStream, ZipArchiveMode.Create, leaveOpen: false))
            {
                // 1. Main quiz.json
                var quizEntry = archive.CreateEntry("quiz.json", CompressionLevel.Optimal);
                await using (var entryStream = quizEntry.Open())
                {
                    await JsonSerializer.SerializeAsync(entryStream, quiz, WriteJsonOptions);
                }

                // 2. All allowed local media files in media/
                var mediaDir = Path.Combine(dir, "media");
                if (Directory.Exists(mediaDir))
                {
                    foreach (var mediaPath in Directory.GetFiles(mediaDir).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                    {
                        var fileName = Path.GetFileName(mediaPath);
                        var ext = Path.GetExtension(fileName);
                        if (!IsSafeSegment(fileName) || string.IsNullOrWhiteSpace(ext) || !AllowedMediaExtensions.Contains(ext))
                            continue;

                        var level = PreCompressedMediaExtensions.Contains(ext)
                            ? CompressionLevel.NoCompression
                            : CompressionLevel.Optimal;
                        var mediaEntry = archive.CreateEntry($"media/{fileName}", level);
                        await using var entryStream = mediaEntry.Open();
                        await using var fileStream = new FileStream(mediaPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
                        await fileStream.CopyToAsync(entryStream);
                    }
                }

                // 3. All translations in translations/*.json
                var transDir = Path.Combine(dir, "translations");
                if (Directory.Exists(transDir))
                {
                    foreach (var transPath in Directory.GetFiles(transDir, "*.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                    {
                        var fileName = Path.GetFileName(transPath);
                        var lang = Path.GetFileNameWithoutExtension(fileName);
                        if (!IsSafeSegment(lang))
                            continue;

                        var transEntry = archive.CreateEntry($"translations/{lang}.json", CompressionLevel.Optimal);
                        await using var entryStream = transEntry.Open();
                        await using var fileStream = new FileStream(transPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
                        await fileStream.CopyToAsync(entryStream);
                    }
                }
            }

            var downloadStream = new FileStream(
                tempZipPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                64 * 1024,
                FileOptions.DeleteOnClose | FileOptions.Asynchronous);

            return (true, null, downloadStream, $"{quiz.Id}.zip");
        }
        catch (Exception ex)
        {
            TryDeleteFile(tempZipPath);
            _logger.LogError(ex, "Failed to export quiz package {QuizId}", quizId);
            return (false, "Export balíčku se nezdařil.", null, null);
        }
    }

    public async Task<(bool Success, string? Error, QuizImportResultDto? Result)> ImportQuizPackageAsync(
        Stream inputStream,
        string originalFileName)
    {
        var tempUploadPath = Path.Combine(Path.GetTempPath(), $"pubquiz-import-{Guid.NewGuid():N}.tmp");
        try
        {
            long uploadedBytes = 0;
            var magicHeader = new byte[4];
            var magicRead = 0;

            await using (var tempFs = new FileStream(tempUploadPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
            {
                var buffer = new byte[64 * 1024];
                int read;
                while ((read = await inputStream.ReadAsync(buffer)) > 0)
                {
                    if (magicRead < 4)
                    {
                        var take = Math.Min(4 - magicRead, read);
                        Array.Copy(buffer, 0, magicHeader, magicRead, take);
                        magicRead += take;
                    }

                    uploadedBytes += read;
                    if (uploadedBytes > MaxImportTotalBytes)
                        return (false, $"Importovaný soubor překračuje maximální povolenou velikost ({MaxImportTotalBytes / (1024 * 1024)} MB).", null);

                    await tempFs.WriteAsync(buffer.AsMemory(0, read));
                }
            }

            if (uploadedBytes == 0)
                return (false, "Importovaný soubor je prázdný.", null);

            var isZip = (magicRead >= 4 && magicHeader[0] == 0x50 && magicHeader[1] == 0x4B &&
                         (magicHeader[2] == 0x03 || magicHeader[2] == 0x05 || magicHeader[2] == 0x07))
                        || originalFileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

            if (!isZip)
            {
                return await ImportLegacyJsonFileAsync(tempUploadPath, uploadedBytes, originalFileName);
            }

            return await ImportZipArchiveFileAsync(tempUploadPath, originalFileName);
        }
        finally
        {
            TryDeleteFile(tempUploadPath);
        }
    }

    private async Task<(bool Success, string? Error, QuizImportResultDto? Result)> ImportLegacyJsonFileAsync(
        string tempJsonPath,
        long fileBytes,
        string originalFileName)
    {
        if (fileBytes > MaxImportJsonEntryBytes)
            return (false, "JSON soubor je příliš velký (max. 5 MB).", null);

        QuizPackage? quiz;
        try
        {
            var json = await File.ReadAllTextAsync(tempJsonPath);
            quiz = JsonSerializer.Deserialize<QuizPackage>(json, ReadJsonOptions);
        }
        catch
        {
            return (false, "Soubor není platný JSON ani ZIP balíček kvízu.", null);
        }

        if (quiz is null)
            return (false, "Soubor neobsahuje platnou definici kvízu.", null);

        var (finalSlug, renamedFromId) = ResolveImportSlug(quiz, originalFileName);
        quiz.Id = finalSlug;

        var (savedOk, savedErr, savedQuiz) = SaveQuiz(quiz);
        if (!savedOk || savedQuiz is null)
            return (false, savedErr ?? "Nepodařilo se uložit importovaný kvíz.", null);

        var detail = LoadDesignerDetail(savedQuiz.Id);
        if (detail is null)
            return (false, "Importovaný kvíz se nepodařilo načíst.", null);

        return (true, null, new QuizImportResultDto(detail, 0, 0, renamedFromId));
    }

    private async Task<(bool Success, string? Error, QuizImportResultDto? Result)> ImportZipArchiveFileAsync(
        string tempZipPath,
        string originalFileName)
    {
        var stagingDir = Path.Combine(_quizzesRoot, $".import-{Guid.NewGuid():N}");
        try
        {
            using var zipFs = new FileStream(tempZipPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
            ZipArchive archive;
            try
            {
                archive = new ZipArchive(zipFs, ZipArchiveMode.Read, leaveOpen: false);
            }
            catch (InvalidDataException)
            {
                return (false, "Soubor není platný ZIP archiv.", null);
            }

            using (archive)
            {
                if (archive.Entries.Count == 0)
                    return (false, "ZIP balíček je prázdný.", null);
                if (archive.Entries.Count > MaxImportArchiveEntries)
                    return (false, $"ZIP balíček obsahuje příliš mnoho položek (max. {MaxImportArchiveEntries}).", null);

                var normalizedEntries = new List<(ZipArchiveEntry Entry, string Path)>();
                foreach (var entry in archive.Entries)
                {
                    if (string.IsNullOrEmpty(entry.FullName))
                        continue;

                    var norm = entry.FullName.Replace('\\', '/');
                    while (norm.StartsWith("./", StringComparison.Ordinal))
                        norm = norm[2..];

                    if (string.IsNullOrWhiteSpace(norm) || norm.EndsWith('/'))
                        continue;

                    if (norm.StartsWith('/') || norm.Contains("..", StringComparison.Ordinal) ||
                        norm.Contains(':') || norm.Contains('\0'))
                    {
                        return (false, $"Archiv obsahuje nepovolenou cestu souboru: {entry.FullName}", null);
                    }

                    // Ignore OS archive metadata junk
                    if (IsArchiveMetadataJunk(norm))
                        continue;

                    normalizedEntries.Add((entry, norm));
                }

                if (normalizedEntries.Count == 0)
                    return (false, "ZIP balíček neobsahuje žádné platné soubory.", null);

                // If the user zipped a folder (e.g. my-quiz/quiz.json, my-quiz/media/...), unwrap the single root folder
                var hasRootQuizJson = normalizedEntries.Any(e => string.Equals(e.Path, "quiz.json", StringComparison.OrdinalIgnoreCase));
                if (!hasRootQuizJson)
                {
                    var firstSegments = normalizedEntries
                        .Select(e =>
                        {
                            var slash = e.Path.IndexOf('/');
                            return slash > 0 ? e.Path[..slash] : string.Empty;
                        })
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    if (firstSegments.Count == 1 && !string.IsNullOrEmpty(firstSegments[0]))
                    {
                        var prefix = firstSegments[0] + "/";
                        var unwrapped = normalizedEntries
                            .Select(e => (e.Entry, Path: e.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? e.Path[prefix.Length..] : e.Path))
                            .ToList();

                        if (unwrapped.Any(e => string.Equals(e.Path, "quiz.json", StringComparison.OrdinalIgnoreCase)))
                            normalizedEntries = unwrapped;
                    }
                }

                var quizEntryTuple = normalizedEntries.FirstOrDefault(e => string.Equals(e.Path, "quiz.json", StringComparison.OrdinalIgnoreCase));
                if (quizEntryTuple.Entry is null)
                    return (false, "ZIP balíček neobsahuje hlavní soubor quiz.json.", null);

                long totalExtracted = 0;

                // 1. Parse quiz.json
                var (quizJsonOk, quizJsonErr, quizJsonBytes) = await ReadEntryBytesBoundedAsync(
                    quizEntryTuple.Entry, MaxImportJsonEntryBytes, totalExtracted, MaxImportTotalBytes);
                if (!quizJsonOk || quizJsonBytes is null)
                    return (false, quizJsonErr ?? "Nepodařilo se přečíst quiz.json.", null);
                totalExtracted += quizJsonBytes.Length;

                QuizPackage? quiz;
                try
                {
                    quiz = JsonSerializer.Deserialize<QuizPackage>(quizJsonBytes, ReadJsonOptions);
                }
                catch
                {
                    return (false, "Soubor quiz.json uvnitř balíčku není platný JSON.", null);
                }

                if (quiz is null)
                    return (false, "Soubor quiz.json uvnitř balíčku je prázdný nebo neplatný.", null);

                Directory.CreateDirectory(stagingDir);
                var stagingMediaDir = Path.Combine(stagingDir, "media");
                Directory.CreateDirectory(stagingMediaDir);

                var mediaRemap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var importedMediaCount = 0;
                var importedTranslationsCount = 0;

                // 2. Extract & validate custom media files and translations
                foreach (var (entry, relPath) in normalizedEntries)
                {
                    if (string.Equals(relPath, "quiz.json", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (relPath.StartsWith("media/", StringComparison.OrdinalIgnoreCase))
                    {
                        var innerPath = relPath["media/".Length..];
                        var rawFileName = Path.GetFileName(innerPath);
                        var ext = Path.GetExtension(rawFileName);
                        if (string.IsNullOrWhiteSpace(rawFileName) || string.IsNullOrWhiteSpace(ext) || !AllowedMediaExtensions.Contains(ext))
                        {
                            return (false, $"Balíček obsahuje nepovolený soubor v media/: {innerPath}", null);
                        }

                        var safeFileName = IsSafeSegment(rawFileName) && !innerPath.Contains('/')
                            ? rawFileName
                            : BuildSafeMediaFileName(rawFileName, ext, stagingMediaDir);

                        var destPath = Path.Combine(stagingMediaDir, safeFileName);
                        if (File.Exists(destPath))
                        {
                            safeFileName = BuildSafeMediaFileName(rawFileName, ext, stagingMediaDir);
                            destPath = Path.Combine(stagingMediaDir, safeFileName);
                        }

                        var (copyOk, copyErr, writtenBytes) = await ExtractEntryToFileBoundedAsync(
                            entry, destPath, MaxImportMediaFileBytes, totalExtracted, MaxImportTotalBytes);
                        if (!copyOk)
                            return (false, copyErr ?? $"Nepodařilo se rozbalit mediální soubor {rawFileName}.", null);

                        totalExtracted += writtenBytes;

                        if (writtenBytes <= 0)
                            return (false, $"Mediální soubor {rawFileName} v balíčku je prázdný.", null);

                        await using (var verifyStream = new FileStream(destPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true))
                        {
                            var contentErr = await ValidateMediaContentAsync(verifyStream, writtenBytes, ext);
                            if (contentErr is not null)
                                return (false, $"Soubor media/{innerPath}: {contentErr}", null);
                        }

                        var newRelPath = $"media/{safeFileName}";
                        if (!string.Equals(relPath, newRelPath, StringComparison.Ordinal))
                        {
                            mediaRemap[relPath] = newRelPath;
                            mediaRemap[innerPath] = newRelPath;
                        }

                        importedMediaCount++;
                        continue;
                    }

                    if (relPath.StartsWith("translations/", StringComparison.OrdinalIgnoreCase) &&
                        relPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    {
                        var innerPath = relPath["translations/".Length..];
                        if (innerPath.Contains('/'))
                            continue;

                        var lang = Path.GetFileNameWithoutExtension(innerPath).Trim().ToLowerInvariant();
                        if (!IsSafeSegment(lang))
                            continue;

                        var (trOk, trErr, trBytes) = await ReadEntryBytesBoundedAsync(
                            entry, MaxImportJsonEntryBytes, totalExtracted, MaxImportTotalBytes);
                        if (!trOk || trBytes is null)
                            return (false, trErr ?? $"Nepodařilo se přečíst překlad {innerPath}.", null);
                        totalExtracted += trBytes.Length;

                        QuizTranslation? tr;
                        try
                        {
                            tr = JsonSerializer.Deserialize<QuizTranslation>(trBytes, ReadJsonOptions);
                        }
                        catch
                        {
                            return (false, $"Soubor překladu translations/{innerPath} není platný JSON.", null);
                        }

                        if (tr is null)
                            continue;

                        tr.Language = lang;
                        var stagingTransDir = Path.Combine(stagingDir, "translations");
                        Directory.CreateDirectory(stagingTransDir);
                        await File.WriteAllTextAsync(
                            Path.Combine(stagingTransDir, $"{lang}.json"),
                            JsonSerializer.Serialize(tr, WriteJsonOptions));
                        importedTranslationsCount++;
                    }
                }

                // Rewrite any remapped media references inside quiz.json
                if (mediaRemap.Count > 0)
                {
                    static string NormalizeRef(string value)
                    {
                        var v = value.Replace('\\', '/');
                        while (v.StartsWith("./", StringComparison.Ordinal))
                            v = v[2..];
                        return v.TrimStart('/');
                    }

                    foreach (var round in quiz.Rounds)
                    {
                        foreach (var q in round.Questions)
                        {
                            if (q.Media is null) continue;
                            var normSrc = NormalizeRef(q.Media.Src);
                            if (mediaRemap.TryGetValue(normSrc, out var mappedSrc))
                                q.Media.Src = mappedSrc;

                            if (!string.IsNullOrWhiteSpace(q.Media.CaptionsSrc))
                            {
                                var normCap = NormalizeRef(q.Media.CaptionsSrc);
                                if (mediaRemap.TryGetValue(normCap, out var mappedCap))
                                    q.Media.CaptionsSrc = mappedCap;
                            }
                        }
                    }
                }

                var (finalSlug, renamedFromId) = ResolveImportSlug(quiz, originalFileName);
                quiz.Id = finalSlug;

                var (valid, validationError, normalizedSlug) = ValidateAndNormalizeQuiz(quiz);
                if (!valid)
                    return (false, validationError ?? "Importovaný kvíz neprošel validací.", null);

                await File.WriteAllTextAsync(
                    Path.Combine(stagingDir, "quiz.json"),
                    JsonSerializer.Serialize(quiz, WriteJsonOptions));

                var targetDir = Path.Combine(_quizzesRoot, normalizedSlug);
                if (Directory.Exists(targetDir))
                {
                    // Guard against concurrent collision between check and move
                    var (retrySlug, _) = ResolveImportSlug(quiz, originalFileName);
                    quiz.Id = retrySlug;
                    await File.WriteAllTextAsync(
                        Path.Combine(stagingDir, "quiz.json"),
                        JsonSerializer.Serialize(quiz, WriteJsonOptions));
                    normalizedSlug = retrySlug;
                    targetDir = Path.Combine(_quizzesRoot, normalizedSlug);
                }

                Directory.Move(stagingDir, targetDir);

                var detail = LoadDesignerDetail(normalizedSlug);
                if (detail is null)
                    return (false, "Importovaný kvíz se nepodařilo načíst.", null);

                return (true, null, new QuizImportResultDto(detail, importedMediaCount, importedTranslationsCount, renamedFromId));
            }
        }
        finally
        {
            TryDeleteDirectory(stagingDir);
        }
    }

    private (string FinalSlug, string? RenamedFromId) ResolveImportSlug(QuizPackage quiz, string originalFileName)
    {
        var baseSlug = NormalizeSlug(quiz.Id);
        if (string.IsNullOrWhiteSpace(baseSlug) || baseSlug == "schema")
            baseSlug = NormalizeSlug(quiz.Title);
        if (string.IsNullOrWhiteSpace(baseSlug) || baseSlug == "schema")
            baseSlug = NormalizeSlug(Path.GetFileNameWithoutExtension(originalFileName));
        if (string.IsNullOrWhiteSpace(baseSlug) || baseSlug == "schema")
            baseSlug = $"import-{DateTimeOffset.UtcNow:yyyyMMddHHmm}";

        if (!Directory.Exists(Path.Combine(_quizzesRoot, baseSlug)))
            return (baseSlug, null);

        var prefix = baseSlug.Length > 36 ? baseSlug[..36].Trim('-') : baseSlug;
        var candidate = $"{prefix}-import";
        if (!Directory.Exists(Path.Combine(_quizzesRoot, candidate)))
            return (candidate, baseSlug);

        for (var i = 2; i <= 999; i++)
        {
            var numbered = $"{prefix}-import-{i}";
            if (!Directory.Exists(Path.Combine(_quizzesRoot, numbered)))
                return (numbered, baseSlug);
        }

        return ($"{prefix}-{Guid.NewGuid().ToString("N")[..6]}", baseSlug);
    }

    private static string BuildSafeMediaFileName(string rawFileName, string ext, string mediaDir)
    {
        var rawBase = Path.GetFileNameWithoutExtension(rawFileName);
        var safeBase = NormalizeSlug(rawBase);
        if (string.IsNullOrWhiteSpace(safeBase))
            safeBase = "media-" + Guid.NewGuid().ToString("N")[..6];

        var lowerExt = ext.ToLowerInvariant();
        var candidate = safeBase + lowerExt;
        if (!File.Exists(Path.Combine(mediaDir, candidate)))
            return candidate;

        return $"{safeBase}-{Guid.NewGuid().ToString("N")[..4]}{lowerExt}";
    }

    private static bool IsArchiveMetadataJunk(string normalizedPath)
    {
        if (normalizedPath.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase))
            return true;

        var fileName = Path.GetFileName(normalizedPath);
        return string.Equals(fileName, ".DS_Store", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, "Thumbs.db", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, "desktop.ini", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith("._", StringComparison.Ordinal);
    }

    private static async Task<(bool Success, string? Error, byte[]? Bytes)> ReadEntryBytesBoundedAsync(
        ZipArchiveEntry entry,
        long maxEntryBytes,
        long totalAlreadyExtracted,
        long maxTotalBytes)
    {
        await using var stream = entry.Open();
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        long entryBytes = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer)) > 0)
        {
            entryBytes += read;
            if (entryBytes > maxEntryBytes)
                return (false, $"Soubor {entry.Name} překračuje povolenou velikost.", null);
            if (totalAlreadyExtracted + entryBytes > maxTotalBytes)
                return (false, "Rozbalená velikost balíčku překračuje povolený limit.", null);
            ms.Write(buffer, 0, read);
        }
        return (true, null, ms.ToArray());
    }

    private static async Task<(bool Success, string? Error, long WrittenBytes)> ExtractEntryToFileBoundedAsync(
        ZipArchiveEntry entry,
        string destinationPath,
        long maxEntryBytes,
        long totalAlreadyExtracted,
        long maxTotalBytes)
    {
        await using var source = entry.Open();
        await using var dest = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
        var buffer = new byte[64 * 1024];
        long entryBytes = 0;
        int read;
        while ((read = await source.ReadAsync(buffer)) > 0)
        {
            entryBytes += read;
            if (entryBytes > maxEntryBytes)
                return (false, $"Mediální soubor {entry.Name} překračuje maximální velikost 50 MB.", entryBytes);
            if (totalAlreadyExtracted + entryBytes > maxTotalBytes)
                return (false, "Rozbalená velikost balíčku překračuje maximální povolený limit.", entryBytes);
            await dest.WriteAsync(buffer.AsMemory(0, read));
        }
        return (true, null, entryBytes);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort cleanup
        }
    }

    public (bool Success, string? Error) SaveTranslation(string quizId, string lang, QuizTranslation translation)
    {
        if (!IsSafeSegment(quizId) || !IsSafeSegment(lang))
            return (false, "Neplatné ID kvízu nebo kód jazyka.");

        var dir = Path.Combine(_quizzesRoot, quizId);
        if (!Directory.Exists(dir))
            return (false, "Kvíz nebyl nalezen.");

        var transDir = Path.Combine(dir, "translations");
        Directory.CreateDirectory(transDir);

        translation.Language = lang.Trim().ToLowerInvariant();
        var targetPath = Path.Combine(transDir, $"{translation.Language}.json");
        var tempPath = targetPath + ".tmp";
        File.WriteAllText(tempPath, JsonSerializer.Serialize(translation, WriteJsonOptions));
        File.Move(tempPath, targetPath, overwrite: true);
        return (true, null);
    }

    public (bool Success, string? Error) DeleteTranslation(string quizId, string lang)
    {
        if (!IsSafeSegment(quizId) || !IsSafeSegment(lang))
            return (false, "Neplatné parametry.");

        var path = Path.Combine(_quizzesRoot, quizId, "translations", $"{lang}.json");
        if (File.Exists(path))
            File.Delete(path);
        return (true, null);
    }

    public List<string> ListMediaFiles(string quizId)
    {
        if (!IsSafeSegment(quizId)) return [];
        var mediaDir = Path.Combine(_quizzesRoot, quizId, "media");
        if (!Directory.Exists(mediaDir)) return [];

        return Directory.GetFiles(mediaDir)
            .Select(f => "media/" + Path.GetFileName(f))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<(bool Success, string? RelativePath, string? Error)> SaveMediaFileAsync(string quizId, IFormFile file)
    {
        if (!IsSafeSegment(quizId))
            return (false, null, "Neplatné ID kvízu.");

        var quizDir = Path.Combine(_quizzesRoot, quizId);
        if (!Directory.Exists(quizDir))
            Directory.CreateDirectory(quizDir);

        if (file.Length <= 0)
            return (false, null, "Nahraný soubor je prázdný.");
        if (file.Length > 50 * 1024 * 1024)
            return (false, null, "Maximální velikost jednoho mediálního souboru je 50 MB.");

        var ext = Path.GetExtension(file.FileName);
        if (string.IsNullOrWhiteSpace(ext) || !AllowedMediaExtensions.Contains(ext))
            return (false, null, $"Nepodporovaný formát souboru ({ext}). Povoleny jsou obrázky, audio (mp3/wav/ogg/m4a), video (mp4/webm) a titulky (.vtt).");

        // Validate uploaded file signature / SVG script safety before persisting to disk
        await using (var checkStream = file.OpenReadStream())
        {
            var contentCheckError = await ValidateMediaContentAsync(checkStream, file.Length, ext);
            if (contentCheckError is not null)
                return (false, null, contentCheckError);
        }

        var rawBase = Path.GetFileNameWithoutExtension(file.FileName);
        var safeBase = NormalizeSlug(rawBase);
        if (string.IsNullOrWhiteSpace(safeBase))
            safeBase = "media-" + Guid.NewGuid().ToString("N")[..6];

        var mediaDir = Path.Combine(quizDir, "media");
        Directory.CreateDirectory(mediaDir);

        var fileName = safeBase + ext.ToLowerInvariant();
        var fullPath = Path.Combine(mediaDir, fileName);
        if (File.Exists(fullPath))
        {
            fileName = $"{safeBase}-{Guid.NewGuid().ToString("N")[..4]}{ext.ToLowerInvariant()}";
            fullPath = Path.Combine(mediaDir, fileName);
        }

        await using var stream = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None);
        await file.CopyToAsync(stream);

        return (true, $"media/{fileName}", null);
    }

    public (bool Success, string? Error) DeleteMediaFile(string quizId, string fileName)
    {
        var fullPath = ResolveMediaFilePath(quizId, fileName);
        if (fullPath is null)
            return (false, "Soubor nebyl nalezen.");

        File.Delete(fullPath);
        return (true, null);
    }

    public string? ResolveMediaFilePath(string quizId, string relativeMediaPath)
    {
        if (!IsSafeSegment(quizId) || string.IsNullOrWhiteSpace(relativeMediaPath))
            return null;

        var quizDir = Path.GetFullPath(Path.Combine(_quizzesRoot, quizId));
        var mediaRoot = Path.GetFullPath(Path.Combine(quizDir, "media"));

        var cleaned = relativeMediaPath.Replace('\\', '/').TrimStart('/');
        if (cleaned.StartsWith("media/", StringComparison.OrdinalIgnoreCase))
            cleaned = cleaned["media/".Length..];

        var fullPath = Path.GetFullPath(Path.Combine(mediaRoot, cleaned));
        if (!fullPath.StartsWith(mediaRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(fullPath, mediaRoot, StringComparison.OrdinalIgnoreCase))
        {
            return null; // Block path traversal
        }

        return File.Exists(fullPath) ? fullPath : null;
    }

    private QuizPackage? LoadRawQuiz(string dir)
    {
        var quizJsonPath = Path.Combine(dir, "quiz.json");
        if (!File.Exists(quizJsonPath))
            return null;

        var quiz = JsonSerializer.Deserialize<QuizPackage>(File.ReadAllText(quizJsonPath), ReadJsonOptions);
        if (quiz is null)
            return null;

        if (string.IsNullOrWhiteSpace(quiz.Id))
            quiz.Id = Path.GetFileName(dir);
        if (string.IsNullOrWhiteSpace(quiz.DefaultLanguage))
            quiz.DefaultLanguage = "cs";

        return quiz;
    }

    private static List<string> DiscoverLanguages(string quizDir, string defaultLang)
    {
        var langs = new List<string> { defaultLang };
        var transDir = Path.Combine(quizDir, "translations");
        if (Directory.Exists(transDir))
        {
            foreach (var file in Directory.GetFiles(transDir, "*.json"))
            {
                var lang = Path.GetFileNameWithoutExtension(file);
                if (!string.IsNullOrWhiteSpace(lang) && !langs.Contains(lang, StringComparer.OrdinalIgnoreCase))
                    langs.Add(lang);
            }
        }
        return langs;
    }

    private static void ApplyTranslation(QuizPackage quiz, QuizTranslation translation)
    {
        if (!string.IsNullOrWhiteSpace(translation.Title))
            quiz.Title = translation.Title;
        if (!string.IsNullOrWhiteSpace(translation.Description))
            quiz.Description = translation.Description;
        if (translation.Rules is { Count: > 0 })
            quiz.Rules = translation.Rules;

        if (translation.Rounds is not null)
        {
            foreach (var round in quiz.Rounds)
            {
                if (translation.Rounds.TryGetValue(round.RoundNumber.ToString(), out var rt))
                {
                    if (!string.IsNullOrWhiteSpace(rt.Title)) round.Title = rt.Title;
                    if (!string.IsNullOrWhiteSpace(rt.Description)) round.Description = rt.Description;
                }
            }
        }

        if (translation.Questions is not null)
        {
            foreach (var round in quiz.Rounds)
            {
                foreach (var q in round.Questions)
                {
                    if (!translation.Questions.TryGetValue(q.Id, out var qt))
                        continue;

                    if (!string.IsNullOrWhiteSpace(qt.Text)) q.Text = qt.Text;
                    if (qt.Options is { Count: > 0 }) q.Options = qt.Options;
                    if (!string.IsNullOrWhiteSpace(qt.CorrectAnswer)) q.CorrectAnswer = qt.CorrectAnswer;
                    if (qt.AcceptedAnswers is { Count: > 0 }) q.AcceptedAnswers = qt.AcceptedAnswers;
                    if (qt.CorrectOrder is { Count: > 0 }) q.CorrectOrder = qt.CorrectOrder;
                    if (!string.IsNullOrWhiteSpace(qt.HostNote)) q.HostNote = qt.HostNote;
                    if (q.Media is not null)
                    {
                        if (!string.IsNullOrWhiteSpace(qt.MediaAltText)) q.Media.AltText = qt.MediaAltText;
                        if (!string.IsNullOrWhiteSpace(qt.MediaTranscript)) q.Media.Transcript = qt.MediaTranscript;
                    }
                }
            }
        }

        if (translation.BonusTasks is not null && quiz.BonusTasks is { Count: > 0 })
        {
            foreach (var task in quiz.BonusTasks)
            {
                if (translation.BonusTasks.TryGetValue(task.Id, out var tt))
                {
                    if (!string.IsNullOrWhiteSpace(tt.Title)) task.Title = tt.Title;
                    if (!string.IsNullOrWhiteSpace(tt.Description)) task.Description = tt.Description;
                }
            }
        }
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);
        }
        foreach (var sub in Directory.GetDirectories(sourceDir))
        {
            CopyDirectoryRecursive(sub, Path.Combine(destDir, Path.GetFileName(sub)));
        }
    }

    public static string NormalizeSlug(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var ascii = AnswerEvaluator.NormalizeText(raw);
        var dashed = SlugInvalidRegex().Replace(ascii, "-").Trim('-');
        return dashed.Length > 48 ? dashed[..48].Trim('-') : dashed;
    }

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex SlugInvalidRegex();

    [GeneratedRegex(@"<\s*(script|foreignObject|iframe|object|embed)\b|\bon[a-z]+\s*=|javascript\s*:|vbscript\s*:", RegexOptions.IgnoreCase)]
    private static partial Regex DangerousSvgContentRegex();

    private static async Task<string?> ValidateMediaContentAsync(Stream stream, long length, string ext)
    {
        var lowerExt = ext.ToLowerInvariant();
        if (lowerExt == ".svg")
        {
            if (length > 2 * 1024 * 1024)
                return "SVG soubor může mít maximálně 2 MB.";

            using var reader = new StreamReader(stream, leaveOpen: true);
            var content = await reader.ReadToEndAsync();
            if (!content.Contains("<svg", StringComparison.OrdinalIgnoreCase))
                return "Nahraný soubor není platný SVG obrázek.";
            if (DangerousSvgContentRegex().IsMatch(content))
                return "SVG soubor obsahuje nepovolené skripty nebo aktivní prvky a byl z bezpečnostních důvodů odmítnut.";
            return null;
        }

        // Magic-byte signature check for raster images to block disguised HTML/scripts
        if (lowerExt is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp")
        {
            var header = new byte[12];
            var read = await stream.ReadAsync(header);
            var valid = lowerExt switch
            {
                ".png" => read >= 8 && header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47,
                ".jpg" or ".jpeg" => read >= 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF,
                ".gif" => read >= 4 && header[0] == 0x47 && header[1] == 0x49 && header[2] == 0x46 && header[3] == 0x38,
                ".webp" => read >= 12 && header[0] == 0x52 && header[1] == 0x49 && header[2] == 0x46 && header[3] == 0x46 &&
                           header[8] == 0x57 && header[9] == 0x45 && header[10] == 0x42 && header[11] == 0x50,
                _ => true
            };
            if (!valid)
                return $"Obsah souboru neodpovídá deklarovanému formátu {lowerExt}.";
        }

        return null;
    }

    public static bool IsSafeMediaReference(string? rawSrc, string? mediaType)
    {
        if (string.IsNullOrWhiteSpace(rawSrc))
            return false;

        var trimmed = rawSrc.Trim();
        if (trimmed.Length > 1024 || trimmed.Any(char.IsControl))
            return false;

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp;

        // Block scheme-like strings (javascript:, data:, vbscript:, file:, etc.) and protocol-relative //evil
        if (trimmed.Contains(':') || trimmed.StartsWith("//", StringComparison.Ordinal))
            return false;

        if (string.Equals(mediaType, "youtube", StringComparison.OrdinalIgnoreCase))
            return trimmed.Length == 11 && trimmed.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

        return !trimmed.Contains("..", StringComparison.Ordinal) && !trimmed.Contains('\\');
    }

    private static bool IsSafeSegment(string value) =>
        !string.IsNullOrWhiteSpace(value) &&
        !value.Contains("..", StringComparison.Ordinal) &&
        !value.Contains('/') &&
        !value.Contains('\\') &&
        value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
}
