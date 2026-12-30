using System.IO.Compression;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PubQuiz.Server.Hubs;
using PubQuiz.Server.Models;
using PubQuiz.Server.Services;
using Xunit;

namespace PubQuiz.Server.Tests;

public sealed class AnswerEvaluatorTests
{
    [Fact]
    public void NormalizeText_StripsCzechDiacriticsAndNormalizesWhitespace()
    {
        var normalized = AnswerEvaluator.NormalizeText("  Příliš, žluťoučký – KŮŇ!  ");
        Assert.Equal("prilis zlutoucky kun", normalized);
    }

    [Fact]
    public void EvaluateTextInput_AcceptsMinorTyposAndRejectsWrongYears()
    {
        var songQ = new QuizQuestion
        {
            Id = "q-song",
            Type = QuestionType.TextInput,
            CorrectAnswer = "Queen – Bohemian Rhapsody",
            AcceptedAnswers = ["Bohemian Rhapsody", "Queen Bohemian Rhapsody"]
        };

        var typoResult = AnswerEvaluator.Evaluate(songQ, "Boheman Rapsody", null, null);
        Assert.Equal(AnswerEvaluation.Correct, typoResult.Evaluation);

        var yearQ = new QuizQuestion
        {
            Id = "q-year",
            Type = QuestionType.TextInput,
            CorrectAnswer = "1989"
        };

        var wrongYear = AnswerEvaluator.Evaluate(yearQ, "1988", null, null);
        Assert.Equal(AnswerEvaluation.Wrong, wrongYear.Evaluation);

        var rightYear = AnswerEvaluator.Evaluate(yearQ, "1989", null, null);
        Assert.Equal(AnswerEvaluation.Correct, rightYear.Evaluation);
    }

    [Fact]
    public void EvaluateOrdering_RequiresExactOrder()
    {
        var q = new QuizQuestion
        {
            Id = "q-ord",
            Type = QuestionType.Ordering,
            Options = ["První", "Druhý", "Třetí"]
        };

        Assert.Equal(AnswerEvaluation.Correct, AnswerEvaluator.Evaluate(q, null, ["První", "Druhý", "Třetí"], null).Evaluation);
        Assert.Equal(AnswerEvaluation.Wrong, AnswerEvaluator.Evaluate(q, null, ["Druhý", "První", "Třetí"], null).Evaluation);
    }

    [Fact]
    public void CalculateScore_AppliesGracePeriodLinearDecayAndJokerRules()
    {
        // Within grace period (5s): full speed bonus (200)
        var fast = AnswerEvaluator.CalculateScore(AnswerEvaluation.Correct, 1000, 200, 5, 30, 3.2, jokerUsed: false);
        Assert.Equal(1000, fast.BasePoints);
        Assert.Equal(200, fast.SpeedBonus);
        Assert.Equal(1200, fast.TotalPoints);

        // Midpoint of decay window (5s..30s -> 17.5s = 50% remaining -> 100 bonus)
        var mid = AnswerEvaluator.CalculateScore(AnswerEvaluation.Correct, 1000, 200, 5, 30, 17.5, jokerUsed: false);
        Assert.Equal(100, mid.SpeedBonus);
        Assert.Equal(1100, mid.TotalPoints);

        // Final Joker Correct -> 2x total gain
        var jokerWin = AnswerEvaluator.CalculateScore(AnswerEvaluation.Correct, 2000, 200, 5, 30, 4.0, jokerUsed: true);
        Assert.Equal(4400, jokerWin.TotalPoints);

        // Final Joker Wrong -> -50% basePoints (-1000)
        var jokerLoss = AnswerEvaluator.CalculateScore(AnswerEvaluation.Wrong, 2000, 200, 5, 30, 10.0, jokerUsed: true);
        Assert.Equal(-1000, jokerLoss.TotalPoints);

        // HalfPoint without Joker -> 500, no speed bonus
        var half = AnswerEvaluator.CalculateScore(AnswerEvaluation.HalfPoint, 1000, 200, 5, 30, 2.0, jokerUsed: false);
        Assert.Equal(500, half.TotalPoints);
        Assert.Equal(0, half.SpeedBonus);
    }
}

public sealed class GameEngineIntegrationTests : IDisposable
{
    private readonly string _tempRoot;

    public GameEngineIntegrationTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "pubquiz-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(_tempRoot, "quizzes", "test-quiz"));
        Directory.CreateDirectory(Path.Combine(_tempRoot, "state"));

        var sampleQuiz = new QuizPackage
        {
            Id = "test-quiz",
            Title = "Testovací kvíz",
            Settings = new QuizSettings
            {
                DefaultTimeLimitSeconds = 30,
                GracePeriodSeconds = 5,
                BasePoints = 1000,
                SpeedBonusMax = 200,
                JokerMode = JokerMode.PreSelect,
                JokerCount = 2
            },
            BonusTasks =
            [
                new BonusTaskDefinition
                {
                    Id = "task-shots",
                    Title = "Panák pro celý tým",
                    Description = "Vedoucí objedná všem členům týmu panáka.",
                    Points = 300,
                    MaxCompletionsPerTeam = 2
                }
            ],
            Rounds =
            [
                new QuizRound
                {
                    RoundNumber = 1,
                    Title = "Kolo 1",
                    IsFinal = false,
                    PointMultiplier = 1.0,
                    Questions =
                    [
                        new QuizQuestion
                        {
                            Id = "r1-q1",
                            Type = QuestionType.MultipleChoice,
                            Text = "Hlavní město ČR?",
                            Options = ["Brno", "Praha", "Ostrava", "Plzeň"],
                            CorrectAnswer = "Praha",
                            HostNote = "Tajná poznámka moderátora",
                            TimeLimitSeconds = 30
                        },
                        new QuizQuestion
                        {
                            Id = "r1-q2",
                            Type = QuestionType.TextInput,
                            Text = "Autor Osudů dobrého vojáka Švejka?",
                            CorrectAnswer = "Jaroslav Hašek",
                            AcceptedAnswers = ["Hašek", "Jaroslav Hašek"],
                            TimeLimitSeconds = 30
                        }
                    ]
                },
                new QuizRound
                {
                    RoundNumber = 2,
                    Title = "Finále",
                    IsFinal = true,
                    PointMultiplier = 2.0,
                    Questions =
                    [
                        new QuizQuestion
                        {
                            Id = "f-q1",
                            Type = QuestionType.MultipleChoice,
                            Text = "Finálová 1",
                            Options = ["A", "B"],
                            CorrectAnswer = "A",
                            TimeLimitSeconds = 20
                        },
                        new QuizQuestion
                        {
                            Id = "f-q2",
                            Type = QuestionType.MultipleChoice,
                            Text = "Finálová 2",
                            Options = ["X", "Y"],
                            CorrectAnswer = "X",
                            TimeLimitSeconds = 20
                        }
                    ]
                }
            ]
        };

        File.WriteAllText(
            Path.Combine(_tempRoot, "quizzes", "test-quiz", "quiz.json"),
            JsonSerializer.Serialize(sampleQuiz, new JsonSerializerOptions { WriteIndented = true }));
    }

    private (GameEngineService Engine, JwtTokenService Tokens) CreateEngine()
    {
        var opts = Options.Create(new PubQuizOptions
        {
            QuizzesDirectory = Path.Combine(_tempRoot, "quizzes"),
            StateDirectory = Path.Combine(_tempRoot, "state"),
            HostPin = "123456",
            JwtSecret = "unit-test-super-secret-key-at-least-32-chars!"
        });
        var env = new FakeHostEnvironment(_tempRoot);
        var repo = new QuizRepository(opts, env, NullLogger<QuizRepository>.Instance);
        var persistence = new StatePersistenceService(opts, env, NullLogger<StatePersistenceService>.Instance);
        var net = new NetworkInfoService(opts);
        var tokens = new JwtTokenService(opts, env);
        var engine = new GameEngineService(repo, persistence, net, new NoopHubContext(), opts, NullLogger<GameEngineService>.Instance);
        return (engine, tokens);
    }

    [Fact]
    public async Task ConcurrentSubmissions_MaintainStrictMonotonicOrderingAndIdempotency()
    {
        var (engine, _) = CreateEngine();
        using var _d = engine;

        await engine.LoadQuizAsync("test-quiz");

        var teams = new List<TeamState>();
        for (var i = 0; i < 12; i++)
        {
            var (ok, team, _) = await engine.JoinOrReconnectTeamAsync(engine.JoinCode, $"Tým {i + 1}", "owl", "#d97706", null);
            Assert.True(ok);
            await engine.RegisterTeamConnectionAsync(team!.Id, $"conn-{i}");
            teams.Add(team);
        }

        // Default AutoStartTimer=false -> enters QuestionReady first, then host starts countdown
        await engine.StartQuestionAsync(0, 0);
        var readySnap = await engine.BuildSnapshotAsync(QuizRoles.Host);
        Assert.Equal(GameState.QuestionReady, readySnap.State);

        // Submissions rejected before countdown starts
        var earlySubmit = await engine.SubmitAnswerAsync(teams[0].Id, new SubmitAnswerRequest("r1-q1", "early", "Praha", null, false));
        Assert.False(earlySubmit.Success);

        await engine.StartCountdownAsync();

        // Role isolation: Player and Screen must NOT see CorrectAnswer or HostNote while QuestionActive
        var playerSnap = await engine.BuildSnapshotAsync(QuizRoles.Player, teams[0].Id);
        var screenSnap = await engine.BuildSnapshotAsync(QuizRoles.Screen);
        var hostSnap = await engine.BuildSnapshotAsync(QuizRoles.Host);

        Assert.Null(playerSnap.CurrentQuestion!.CorrectAnswer);
        Assert.Null(playerSnap.CurrentQuestion.HostNote);
        Assert.Null(screenSnap.CurrentQuestion!.CorrectAnswer);
        Assert.Equal("Praha", hostSnap.CurrentQuestion!.CorrectAnswer);
        Assert.Equal("Tajná poznámka moderátora", hostSnap.CurrentQuestion.HostNote);

        // Fire all 12 submissions concurrently
        var tasks = teams.Select(t => engine.SubmitAnswerAsync(
            t.Id,
            new SubmitAnswerRequest("r1-q1", $"sub-{t.Id}", "Praha", null, false)));
        var results = await Task.WhenAll(tasks);

        Assert.All(results, r => Assert.True(r.Success));
        var sequences = results.Select(r => r.AnswerSequence!.Value).OrderBy(x => x).ToList();
        Assert.Equal(Enumerable.Range(1, 12).ToList(), sequences);

        // Auto-locked once all connected teams answered -> lockReason must reflect "allAnswered", not "timeExpired"
        var lockedSnap = await engine.BuildSnapshotAsync(QuizRoles.Screen);
        Assert.Equal(GameState.QuestionLocked, lockedSnap.State);
        Assert.Equal("allAnswered", lockedSnap.CurrentQuestion!.LockReason);

        // Starting next question clears LockReason; manual lock sets "manual"
        await engine.StartQuestionAsync(0, 1, autoStartOverride: true);
        var nextActive = await engine.BuildSnapshotAsync(QuizRoles.Screen);
        Assert.Null(nextActive.CurrentQuestion!.LockReason);
        await engine.LockQuestionAsync();
        var manuallyLocked = await engine.BuildSnapshotAsync(QuizRoles.Screen);
        Assert.Equal("manual", manuallyLocked.CurrentQuestion!.LockReason);
    }

    [Fact]
    public async Task PauseEditResumeAndHostOverrideAndPreSelectJoker_WorkEndToEnd()
    {
        var (engine, _) = CreateEngine();
        using var _d = engine;

        await engine.LoadQuizAsync("test-quiz");
        var (_, teamA, _) = await engine.JoinOrReconnectTeamAsync(engine.JoinCode, "Sovy", "owl", "#d97706", null);
        var (_, teamB, _) = await engine.JoinOrReconnectTeamAsync(engine.JoinCode, "Lišky", "fox", "#059669", null);
        await engine.RegisterTeamConnectionAsync(teamA!.Id, "conn-a");
        await engine.RegisterTeamConnectionAsync(teamB!.Id, "conn-b");

        // Question 2 (TextInput) -> Open -> Start Countdown -> Pause -> Edit BasePoints -> Resume
        await engine.StartQuestionAsync(0, 1);
        await engine.StartCountdownAsync();
        Assert.True((await engine.PauseQuestionAsync()).Success);
        Assert.True((await engine.UpdateQuestionParamsAsync(new UpdateQuestionParamsRequest(40, 25, 1500, 300, 5, null, null, null))).Success);
        Assert.True((await engine.ResumeQuestionAsync()).Success);

        // Team A submits partial answer, Team B submits typo-correct answer
        await engine.SubmitAnswerAsync(teamA!.Id, new SubmitAnswerRequest("r1-q2", "s1", "Jarda", null, false));
        await engine.SubmitAnswerAsync(teamB!.Id, new SubmitAnswerRequest("r1-q2", "s2", "Jaroslav Hasek", null, false));

        // Host overrides Team A to HalfPoint before reveal
        Assert.True((await engine.OverrideAnswerEvaluationAsync(new OverrideEvaluationRequest(teamA.Id, AnswerEvaluation.HalfPoint))).Success);
        Assert.True((await engine.RevealAnswerAsync()).Success);

        var revealed = await engine.BuildSnapshotAsync(QuizRoles.Screen);
        Assert.Equal("Jaroslav Hašek", revealed.CurrentQuestion!.CorrectAnswer);
        var scoreA = revealed.Leaderboard.First(x => x.TeamId == teamA.Id).Score;
        var scoreB = revealed.Leaderboard.First(x => x.TeamId == teamB.Id).Score;
        Assert.Equal(750, scoreA); // Half of overridden 1500
        // 40s limit, 25s remaining => 15s elapsed (5s grace, 35s decay window => 25/35 * 300 = 214 bonus)
        Assert.InRange(scoreB, 1710, 1718);

        // Final Round PreSelect Joker: Team A selects f-q1 and misses it -> -1000 penalty!
        await engine.StartRoundIntroAsync(1);
        Assert.True((await engine.PreSelectJokersAsync(teamA.Id, ["f-q1"])).Success);
        await engine.StartQuestionAsync(1, 0);
        await engine.StartCountdownAsync();
        await engine.LockQuestionAsync();
        await engine.RevealAnswerAsync();

        var afterFinalQ1 = await engine.BuildSnapshotAsync(QuizRoles.Host);
        var finalScoreA = afterFinalQ1.Leaderboard.First(x => x.TeamId == teamA.Id).Score;
        Assert.Equal(750 - 1000, finalScoreA); // Base 2000 * -0.5 = -1000 penalty for missed pre-selected Joker!
    }

    [Fact]
    public async Task CrashRecovery_RestoresActiveQuestionAsPausedWithScoresIntact()
    {
        string teamId;
        {
            var (engine1, _) = CreateEngine();
            using var _d1 = engine1;
            await engine1.LoadQuizAsync("test-quiz");
            var (_, team, _) = await engine1.JoinOrReconnectTeamAsync(engine1.JoinCode, "Vlci", "wolf", "#2563eb", null);
            teamId = team!.Id;
            await engine1.AdjustTeamScoreAsync(new ManualScoreAdjustmentRequest(teamId, 500, "Bonus"));
            await engine1.StartQuestionAsync(0, 0, autoStartOverride: true);
        }

        // Simulate restart -> new engine reads active-session.json
        var (engine2, tokens) = CreateEngine();
        using var _d2 = engine2;

        var snap = await engine2.BuildSnapshotAsync(QuizRoles.Host);
        Assert.Equal(GameState.QuestionActive, snap.State);
        Assert.True(snap.CurrentQuestion!.IsPaused);
        Assert.Single(snap.Leaderboard);
        Assert.Equal(500, snap.Leaderboard[0].Score);

        // Verify JWT issuance & validation
        Assert.True(tokens.VerifyHostPin("123456"));
        var (jwt, _) = tokens.IssueToken(QuizRoles.Player, teamId, "Vlci");
        var principal = tokens.ValidateToken(jwt);
        Assert.NotNull(principal);
        Assert.Equal(teamId, principal!.FindFirst("teamId")?.Value);
    }

    [Fact]
    public async Task ReloadRaceAndRecoveryCode_NeverDropsTeamOrLosesProgress()
    {
        var (engine, _) = CreateEngine();
        using var _d = engine;

        await engine.LoadQuizAsync("test-quiz");
        var (ok, team, _) = await engine.JoinOrReconnectTeamAsync(engine.JoinCode, "Nezničitelní", "v2:fox:crown:sunglasses:happy:rays", "#b45309", null);
        Assert.True(ok);
        await engine.AdjustTeamScoreAsync(new ManualScoreAdjustmentRequest(team!.Id, 1250, "Progress"));

        // Simulate page reload race: conn-2 opens BEFORE conn-1 finishes disconnecting
        await engine.RegisterTeamConnectionAsync(team.Id, "conn-1");
        await engine.RegisterTeamConnectionAsync(team.Id, "conn-2");
        await engine.UnregisterTeamConnectionAsync(team.Id, "conn-1");

        var afterReload = await engine.BuildSnapshotAsync(QuizRoles.Host);
        Assert.True(afterReload.Leaderboard.Single().IsConnected);

        // Simulate phone battery dying (all sockets drop), then teammate reclaims via same team name OR recovery code
        await engine.UnregisterTeamConnectionAsync(team.Id, "conn-2");
        var offlineSnap = await engine.BuildSnapshotAsync(QuizRoles.Host);
        Assert.False(offlineSnap.Leaderboard.Single().IsConnected);

        var (rejoinOk, rejoined, err) = await engine.RejoinTeamAsync(new RejoinTeamRequest(null, team.RecoveryCode, null, null));
        Assert.True(rejoinOk, err);
        Assert.Equal(team.Id, rejoined!.Id);
        Assert.Equal(1250, rejoined.Score);

        // Also test seamless offline name reclaim
        var (nameReclaimOk, nameReclaimed, _) = await engine.JoinOrReconnectTeamAsync(engine.JoinCode, "Nezničitelní", null, null, null);
        Assert.True(nameReclaimOk);
        Assert.Equal(team.Id, nameReclaimed!.Id);
        Assert.Equal(1250, nameReclaimed.Score);
    }

    [Fact]
    public void QuizRepository_DesignerCrudSaveDuplicateAndDelete()
    {
        var opts = Options.Create(new PubQuizOptions { QuizzesDirectory = Path.Combine(_tempRoot, "quizzes"), StateDirectory = Path.Combine(_tempRoot, "state") });
        var repo = new QuizRepository(opts, new FakeHostEnvironment(_tempRoot), NullLogger<QuizRepository>.Instance);

        var newQuiz = new QuizPackage
        {
            Id = "Můj Nový Kvíz!",
            Title = "Můj Nový Kvíz",
            Settings = new QuizSettings { AutoStartTimer = false, BasePoints = 1000, SpeedBonusMax = 200, GracePeriodSeconds = 5 },
            Rounds =
            [
                new QuizRound
                {
                    RoundNumber = 1,
                    Title = "První kolo",
                    Questions =
                    [
                        new QuizQuestion { Id = "q1", Type = QuestionType.MultipleChoice, Text = "2+2?", Options = ["3", "4"], CorrectAnswer = "4" }
                    ]
                }
            ]
        };

        var (ok, err, saved) = repo.SaveQuiz(newQuiz);
        Assert.True(ok, err);
        Assert.Equal("muj-novy-kviz", saved!.Id);

        var detail = repo.LoadDesignerDetail("muj-novy-kviz");
        Assert.NotNull(detail);
        Assert.Equal("Můj Nový Kvíz", detail!.Quiz.Title);

        var (dupOk, dupErr, dup) = repo.DuplicateQuiz("muj-novy-kviz", "kopie-kvizu", "Kopie");
        Assert.True(dupOk, dupErr);
        Assert.Equal("kopie-kvizu", dup!.Id);

        var (delOk, _) = repo.DeleteQuiz("kopie-kvizu");
        Assert.True(delOk);
        Assert.Null(repo.LoadDesignerDetail("kopie-kvizu"));
    }

    [Fact]
    public async Task LobbyQrAndLeaderboard_ReturnToPreviousScreenAndPreserveTimer()
    {
        var (engine, _) = CreateEngine();
        using var _d = engine;

        await engine.LoadQuizAsync("test-quiz");

        // At quiz start on initial Lobby, returning to previous screen is NOT available
        var initialSnap = await engine.BuildSnapshotAsync(QuizRoles.Host);
        Assert.Equal(GameState.Lobby, initialSnap.State);
        Assert.False(initialSnap.CanReturnToPreviousScreen);
        Assert.False((await engine.ReturnToPreviousScreenAsync()).Success);

        // Start Question 1 and run countdown -> jump to Lobby QR -> return safely paused with time preserved!
        await engine.StartQuestionAsync(0, 0, autoStartOverride: true);
        Assert.True((await engine.ShowLobbyQrAsync()).Success);
        var qrSnap = await engine.BuildSnapshotAsync(QuizRoles.Host);
        Assert.Equal(GameState.Lobby, qrSnap.State);
        Assert.True(qrSnap.CanReturnToPreviousScreen);
        Assert.Equal(GameState.QuestionActive, qrSnap.ReturnScreenState);

        // Switch from Lobby QR -> Leaderboard -> original QuestionActive return target MUST be preserved!
        Assert.True((await engine.ShowLeaderboardAsync()).Success);
        var lbSnap = await engine.BuildSnapshotAsync(QuizRoles.Host);
        Assert.Equal(GameState.Leaderboard, lbSnap.State);
        Assert.True(lbSnap.CanReturnToPreviousScreen);
        Assert.Equal(GameState.QuestionActive, lbSnap.ReturnScreenState);

        // Return to previous screen -> restores QuestionActive in Paused state with remaining seconds intact
        Assert.True((await engine.ReturnToPreviousScreenAsync()).Success);
        var restoredSnap = await engine.BuildSnapshotAsync(QuizRoles.Host);
        Assert.Equal(GameState.QuestionActive, restoredSnap.State);
        Assert.True(restoredSnap.CurrentQuestion!.IsPaused);
        Assert.True((restoredSnap.CurrentQuestion.PausedRemainingSeconds ?? 0) > 20);
        Assert.False(restoredSnap.CanReturnToPreviousScreen);

        // Unified AdvanceNext from temporary QR (Lobby) advances forward (LockQuestion) just like Leaderboard!
        Assert.True((await engine.ShowLobbyQrAsync()).Success);
        Assert.True((await engine.AdvanceNextAsync()).Success);
        var advancedSnap = await engine.BuildSnapshotAsync(QuizRoles.Host);
        Assert.Equal(GameState.QuestionLocked, advancedSnap.State);
    }

    [Fact]
    public void LocalTlsCertificateService_GeneratesAndReusesValidLocalLanCertificate()
    {
        var httpsOpts = new HttpsOptions { Enabled = true, Port = 5443 };
        var first = LocalTlsCertificateService.LoadOrCreateCertificate(httpsOpts, _tempRoot, "state");
        using var cert1 = first.Certificate;

        Assert.True(cert1.HasPrivateKey);
        Assert.NotNull(first.CaCertificatePemPath);
        Assert.True(File.Exists(first.CaCertificatePemPath));
        Assert.True(cert1.NotAfter.ToUniversalTime() > DateTime.UtcNow.AddDays(300));
        Assert.True(cert1.NotAfter.ToUniversalTime() <= DateTime.UtcNow.AddDays(398));

        var sanText = cert1.Extensions["2.5.29.17"]?.Format(false) ?? string.Empty;
        Assert.Contains("localhost", sanText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("127.0.0.1", sanText, StringComparison.Ordinal);

        // Second invocation must reuse the persisted server cert with the same thumbprint
        var second = LocalTlsCertificateService.LoadOrCreateCertificate(httpsOpts, _tempRoot, "state");
        using var cert2 = second.Certificate;
        Assert.Equal(cert1.Thumbprint, cert2.Thumbprint);
    }

    [Fact]
    public async Task SecurityHardening_BlocksHostPoisoningUnsafeMediaSvgXssAndPathTraversal()
    {
        var opts = Options.Create(new PubQuizOptions
        {
            QuizzesDirectory = Path.Combine(_tempRoot, "quizzes"),
            StateDirectory = Path.Combine(_tempRoot, "state"),
            HostPin = "123456",
            JwtSecret = "unit-test-super-secret-key-at-least-32-chars!",
            Https = new HttpsOptions { Enabled = true, Port = 5443 }
        });
        var env = new FakeHostEnvironment(_tempRoot);
        var repo = new QuizRepository(opts, env, NullLogger<QuizRepository>.Instance);
        var net = new NetworkInfoService(opts);
        net.SetBoundEndpoint("https", 5443);

        // 1. Host header poisoning must be ignored in local mode (never advertise evil-phishing.com or downgrade to http)
        var baseUrl = net.GetPublicBaseUrl("http", "evil-phishing.com");
        Assert.StartsWith("https://", baseUrl, StringComparison.Ordinal);
        Assert.DoesNotContain("evil-phishing.com", baseUrl, StringComparison.OrdinalIgnoreCase);

        // 2. Unsafe media URLs blocked
        Assert.False(QuizRepository.IsSafeMediaReference("javascript:alert(1)", "image"));
        Assert.False(QuizRepository.IsSafeMediaReference("data:text/html,<script>alert(1)</script>", "image"));
        Assert.False(QuizRepository.IsSafeMediaReference("file:///etc/passwd", "image"));
        Assert.False(QuizRepository.IsSafeMediaReference("../../state/runtime-secrets.json", "image"));
        Assert.False(QuizRepository.IsSafeMediaReference("//evil.example/a.png", "image"));
        Assert.True(QuizRepository.IsSafeMediaReference("media/sample.png", "image"));
        Assert.True(QuizRepository.IsSafeMediaReference("https://cdn.example.com/photo.jpg", "image"));
        Assert.True(QuizRepository.IsSafeMediaReference("dQw4w9WgXcQ", "youtube"));

        // 3. Path traversal blocked on media lookup
        Assert.Null(repo.ResolveMediaFilePath("test-quiz", "../../state/runtime-secrets.json"));
        Assert.Null(repo.ResolveMediaFilePath("../state", "runtime-secrets.json"));

        // 4. SVG script injection & fake PNG magic-byte mismatch blocked on upload
        var maliciousSvg = CreateFormFile("xss.svg", "<svg xmlns='http://www.w3.org/2000/svg'><script>alert(1)</script></svg>");
        var (svgOk, _, svgErr) = await repo.SaveMediaFileAsync("test-quiz", maliciousSvg);
        Assert.False(svgOk);
        Assert.NotNull(svgErr);

        var fakePng = CreateFormFile("evil.png", "<html><script>alert(1)</script></html>");
        var (pngOk, _, pngErr) = await repo.SaveMediaFileAsync("test-quiz", fakePng);
        Assert.False(pngOk);
        Assert.NotNull(pngErr);

        // 5. Oversized answer & invalid avatar fields sanitized safely
        var (engine, _) = CreateEngine();
        using var _d = engine;
        await engine.LoadQuizAsync("test-quiz");
        var (joinOk, team, _) = await engine.JoinOrReconnectTeamAsync(
            engine.JoinCode, "Bezpečný Tým", "bad<script>", "red;background:url(evil)", null);
        Assert.True(joinOk);
        Assert.Equal("#b45309", team!.AvatarColor);
        Assert.Equal("v2:owl:none:none:happy:solid", team.AvatarId);
        Assert.Equal(6, engine.JoinCode.Length);
        Assert.Equal(6, engine.ScreenCode.Length);
        Assert.True(team.RecoveryCode.Length >= 6);

        await engine.StartQuestionAsync(0, 1, autoStartOverride: true);
        var hugeAnswer = new string('A', 20_000);
        var submitRes = await engine.SubmitAnswerAsync(team.Id, new SubmitAnswerRequest("r1-q2", "s-huge", hugeAnswer, null, false));
        Assert.True(submitRes.Success);
        var hostSnap = await engine.BuildSnapshotAsync(QuizRoles.Host);
        var savedAns = hostSnap.HostAnswers!.Single(a => a.TeamId == team.Id).AnswerText;
        Assert.True(savedAns!.Length <= 300);
    }

    [Fact]
    public async Task DismissPlayerMessage_PersistsAcrossReloadsAndOnlyHidesForThatTeam()
    {
        string teamAId;
        string teamBId;
        string msgId;

        {
            var (engine1, _) = CreateEngine();
            using var _d1 = engine1;
            await engine1.LoadQuizAsync("test-quiz");
            var (_, teamA, _) = await engine1.JoinOrReconnectTeamAsync(engine1.JoinCode, "Tým A", "owl", "#b45309", null);
            var (_, teamB, _) = await engine1.JoinOrReconnectTeamAsync(engine1.JoinCode, "Tým B", "fox", "#1d4ed8", null);
            teamAId = teamA!.Id;
            teamBId = teamB!.Id;

            Assert.True((await engine1.SendPlayerMessageAsync(new SendPlayerMessageRequest("Krátká zpráva pro všechny", null))).Success);
            var snapA = await engine1.BuildSnapshotAsync(QuizRoles.Player, teamAId);
            Assert.Single(snapA.Messages);
            msgId = snapA.Messages[0].Id;

            Assert.True((await engine1.DismissPlayerMessageAsync(teamAId, msgId)).Success);
            var afterDismissA = await engine1.BuildSnapshotAsync(QuizRoles.Player, teamAId);
            var afterDismissB = await engine1.BuildSnapshotAsync(QuizRoles.Player, teamBId);
            Assert.Empty(afterDismissA.Messages);
            Assert.Single(afterDismissB.Messages);
        }

        // Reload engine from persisted active-session.json -> Team A must STILL not see the dismissed message!
        var (engine2, _) = CreateEngine();
        using var _d2 = engine2;
        var reloadedA = await engine2.BuildSnapshotAsync(QuizRoles.Player, teamAId);
        var reloadedB = await engine2.BuildSnapshotAsync(QuizRoles.Player, teamBId);
        Assert.Empty(reloadedA.Messages);
        Assert.Single(reloadedB.Messages);
        Assert.Equal(msgId, reloadedB.Messages[0].Id);
    }

    [Fact]
    public async Task BonusTasks_ClaimReviewApproveRejectAndMaxLimitWorkEndToEnd()
    {
        string teamId;
        {
            var (engine, _) = CreateEngine();
            using var _d = engine;
            await engine.LoadQuizAsync("test-quiz");
            var (_, team, _) = await engine.JoinOrReconnectTeamAsync(engine.JoinCode, "Pivní borci", "beer", "#b45309", null);
            teamId = team!.Id;

            // 1. Team reports completion -> Pending in host queue, score still 0
            Assert.True((await engine.ClaimBonusTaskAsync(teamId, new ClaimBonusTaskRequest("task-shots", "Stůl 3 – 5× zelená"))).Success);
            var hostPending = await engine.BuildSnapshotAsync(QuizRoles.Host);
            Assert.Single(hostPending.BonusTasks);
            Assert.Single(hostPending.HostTaskClaims!);
            Assert.Equal(BonusTaskClaimStatus.Pending, hostPending.HostTaskClaims![0].Status);
            Assert.Equal(0, hostPending.Leaderboard.Single().Score);

            // 2. Host rejects -> slot is freed, score stays 0
            var firstClaimId = hostPending.HostTaskClaims[0].Id;
            Assert.True((await engine.ReviewBonusTaskClaimAsync(new ReviewBonusTaskClaimRequest(firstClaimId, Approve: false, "Jeden člen chyběl"))).Success);
            var afterReject = await engine.BuildSnapshotAsync(QuizRoles.Player, teamId);
            Assert.Equal(0, afterReject.Self!.Score);
            Assert.Equal(BonusTaskClaimStatus.Rejected, afterReject.Self.TaskClaims[0].Status);

            // 3. Team re-claims twice (maxCompletionsPerTeam = 2) and Host approves both -> +600 points
            Assert.True((await engine.ClaimBonusTaskAsync(teamId, new ClaimBonusTaskRequest("task-shots", "Teď už všichni!"))).Success);
            var c1 = (await engine.BuildSnapshotAsync(QuizRoles.Host)).HostTaskClaims!.First(c => c.Status == BonusTaskClaimStatus.Pending);
            Assert.True((await engine.ReviewBonusTaskClaimAsync(new ReviewBonusTaskClaimRequest(c1.Id, Approve: true, "Na zdraví!"))).Success);

            Assert.True((await engine.ClaimBonusTaskAsync(teamId, new ClaimBonusTaskRequest("task-shots", "Druhá runda"))).Success);
            var c2 = (await engine.BuildSnapshotAsync(QuizRoles.Host)).HostTaskClaims!.First(c => c.Status == BonusTaskClaimStatus.Pending);
            Assert.True((await engine.ReviewBonusTaskClaimAsync(new ReviewBonusTaskClaimRequest(c2.Id, Approve: true, null))).Success);

            var afterTwo = await engine.BuildSnapshotAsync(QuizRoles.Player, teamId);
            Assert.Equal(600, afterTwo.Self!.Score);

            // 4. Third claim MUST be blocked because maxCompletionsPerTeam = 2 is reached
            var third = await engine.ClaimBonusTaskAsync(teamId, new ClaimBonusTaskRequest("task-shots", "Třetí runda"));
            Assert.False(third.Success);
        }

        // 5. Persisted across server restart
        var (engine2, _) = CreateEngine();
        using var _d2 = engine2;
        var reloaded = await engine2.BuildSnapshotAsync(QuizRoles.Player, teamId);
        Assert.Equal(600, reloaded.Self!.Score);
        Assert.Equal(2, reloaded.Self.TaskClaims.Count(c => c.Status == BonusTaskClaimStatus.Approved));
    }

    [Fact]
    public void ScreenAuth_RequiresHostPinOrSingleUseLaunchToken()
    {
        var (_, tokens) = CreateEngine();

        // Host PIN authenticates screen; wrong PIN rejected
        Assert.True(tokens.VerifyHostPin("123456"));
        Assert.False(tokens.VerifyHostPin("000000"));

        // Single-use launch token minted by host works strictly once and cannot be replayed
        var (launchToken, expires) = tokens.CreateScreenLaunchToken(TimeSpan.FromMinutes(5));
        Assert.False(string.IsNullOrWhiteSpace(launchToken));
        Assert.True(expires > DateTimeOffset.UtcNow);
        Assert.True(tokens.ConsumeScreenLaunchToken(launchToken));
        Assert.False(tokens.ConsumeScreenLaunchToken(launchToken)); // replay blocked!

        // Expired launch token is rejected
        var (expiredToken, _) = tokens.CreateScreenLaunchToken(TimeSpan.FromMilliseconds(-1));
        Assert.False(tokens.ConsumeScreenLaunchToken(expiredToken));
    }

    [Fact]
    public async Task JoinCode_RotatesOnLoadQuizAndResetSession_AndPreservesOnLanguageSwitch()
    {
        string codeAfterReset;
        {
            var (engine, _) = CreateEngine();
            using var _d = engine;
            var initialCode = engine.JoinCode;
            Assert.Equal(6, initialCode.Length);

            // 1. Loading a quiz rotates JoinCode immediately and invalidates the old code
            Assert.True((await engine.LoadQuizAsync("test-quiz")).Success);
            var codeAfterLoad = engine.JoinCode;
            Assert.Equal(6, codeAfterLoad.Length);
            Assert.NotEqual(initialCode, codeAfterLoad);

            var (oldJoinOk, _, _) = await engine.JoinOrReconnectTeamAsync(initialCode, "Starý kód", "owl", "#b45309", null);
            Assert.False(oldJoinOk);

            var (newJoinOk, team, _) = await engine.JoinOrReconnectTeamAsync(codeAfterLoad, "Nový tým", "owl", "#b45309", null);
            Assert.True(newJoinOk);
            Assert.NotNull(team);

            var snapAfterLoad = await engine.BuildSnapshotAsync(QuizRoles.Screen);
            Assert.Equal(codeAfterLoad, snapAfterLoad.JoinCode);
            Assert.EndsWith($"/play?join={codeAfterLoad}", snapAfterLoad.JoinUrl);

            // 2. Switching language of the running quiz does NOT rotate JoinCode
            Assert.True((await engine.SetQuizLanguageAsync("cs")).Success);
            Assert.Equal(codeAfterLoad, engine.JoinCode);

            // 3. Resetting the session (default) rotates JoinCode again, clears teams, and invalidates previous code
            Assert.True((await engine.ResetSessionAsync()).Success);
            codeAfterReset = engine.JoinCode;
            Assert.Equal(6, codeAfterReset.Length);
            Assert.NotEqual(codeAfterLoad, codeAfterReset);

            var (staleJoinOk, _, _) = await engine.JoinOrReconnectTeamAsync(codeAfterLoad, "Po resetu starý", "fox", "#1d4ed8", null);
            Assert.False(staleJoinOk);

            var (freshJoinOk, _, _) = await engine.JoinOrReconnectTeamAsync(codeAfterReset, "Po resetu nový", "fox", "#1d4ed8", null);
            Assert.True(freshJoinOk);
            Assert.False(await engine.TeamExistsAsync(team!.Id));
        }

        // 4. New JoinCode persists across server restart
        var (engine2, _) = CreateEngine();
        using var _d2 = engine2;
        Assert.Equal(codeAfterReset, engine2.JoinCode);
    }

    [Fact]
    public async Task AdjustTeamScore_RequiresReasonAndExposesFullHistoryToHost()
    {
        string teamId;
        {
            var (engine, _) = CreateEngine();
            using var _d = engine;
            await engine.LoadQuizAsync("test-quiz");
            var (ok, team, _) = await engine.JoinOrReconnectTeamAsync(engine.JoinCode, "Korekční tým", "owl", "#b45309", null);
            Assert.True(ok);
            teamId = team!.Id;

            // Missing or whitespace-only reason MUST be rejected without changing score
            var emptyRes = await engine.AdjustTeamScoreAsync(new ManualScoreAdjustmentRequest(teamId, 250, ""));
            Assert.False(emptyRes.Success);
            var spacesRes = await engine.AdjustTeamScoreAsync(new ManualScoreAdjustmentRequest(teamId, 250, "   "));
            Assert.False(spacesRes.Success);

            // Zero delta MUST be rejected
            var zeroRes = await engine.AdjustTeamScoreAsync(new ManualScoreAdjustmentRequest(teamId, 0, "Nulová korekce"));
            Assert.False(zeroRes.Success);

            // Valid adjustments with reasons succeed and preserve complete history
            Assert.True((await engine.AdjustTeamScoreAsync(new ManualScoreAdjustmentRequest(teamId, 500, "Uznaný překlep v otázce 2"))).Success);
            await Task.Delay(15);
            Assert.True((await engine.AdjustTeamScoreAsync(new ManualScoreAdjustmentRequest(teamId, -250, "Pozdní oprava bodování"))).Success);

            var hostSnap = await engine.BuildSnapshotAsync(QuizRoles.Host);
            var hostTeam = hostSnap.HostTeams!.Single(ht => ht.TeamId == teamId);
            Assert.Equal(250, hostTeam.Score);
            Assert.Equal(2, hostTeam.ManualAdjustments.Count);
            // Ordered newest first
            Assert.Equal(-250, hostTeam.ManualAdjustments[0].Delta);
            Assert.Equal("Pozdní oprava bodování", hostTeam.ManualAdjustments[0].Reason);
            Assert.Equal(500, hostTeam.ManualAdjustments[1].Delta);
            Assert.Equal("Uznaný překlep v otázce 2", hostTeam.ManualAdjustments[1].Reason);
        }

        // Persists across restart
        var (engine2, _) = CreateEngine();
        using var _d2 = engine2;
        var reloaded = await engine2.BuildSnapshotAsync(QuizRoles.Host);
        var reloadedTeam = reloaded.HostTeams!.Single(ht => ht.TeamId == teamId);
        Assert.Equal(2, reloadedTeam.ManualAdjustments.Count);
        Assert.Equal("Pozdní oprava bodování", reloadedTeam.ManualAdjustments[0].Reason);
        Assert.Equal("Uznaný překlep v otázce 2", reloadedTeam.ManualAdjustments[1].Reason);
    }

    [Fact]
    public async Task QuizPackage_ExportAndImportZip_RoundTripsJsonMediaAndTranslationsWithoutOverwritingExisting()
    {
        var opts = Options.Create(new PubQuizOptions
        {
            QuizzesDirectory = Path.Combine(_tempRoot, "quizzes"),
            StateDirectory = Path.Combine(_tempRoot, "state")
        });
        var repo = new QuizRepository(opts, new FakeHostEnvironment(_tempRoot), NullLogger<QuizRepository>.Instance);

        // Attach custom media (SVG, PNG with valid header, VTT captions) and an EN translation to test-quiz
        var quiz = repo.LoadQuiz("test-quiz")!;
        quiz.Rounds[0].Questions[0].Media = new MediaAttachment
        {
            Type = "image",
            Src = "media/logo.svg",
            CaptionsSrc = "media/subs.vtt",
            PlaybackMode = "duringQuestion"
        };
        Assert.True(repo.SaveQuiz(quiz).Success);

        var svgBytes = System.Text.Encoding.UTF8.GetBytes("<svg xmlns='http://www.w3.org/2000/svg'><circle r='10'/></svg>");
        var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D };
        var vttBytes = System.Text.Encoding.UTF8.GetBytes("WEBVTT\n\n00:00.000 --> 00:03.000\nHello\n");

        var mediaDir = Path.Combine(_tempRoot, "quizzes", "test-quiz", "media");
        Directory.CreateDirectory(mediaDir);
        await File.WriteAllBytesAsync(Path.Combine(mediaDir, "logo.svg"), svgBytes);
        await File.WriteAllBytesAsync(Path.Combine(mediaDir, "photo.png"), pngBytes);
        await File.WriteAllBytesAsync(Path.Combine(mediaDir, "subs.vtt"), vttBytes);

        var saveTr = repo.SaveTranslation("test-quiz", "en", new QuizTranslation
        {
            Language = "en",
            Title = "Test Quiz EN",
            Questions = new Dictionary<string, QuestionTranslation>
            {
                ["r1-q1"] = new() { Text = "Capital of Czechia?" }
            }
        });
        Assert.True(saveTr.Success);

        // Export to ZIP package
        var (expOk, expErr, expStream, fileName) = await repo.ExportQuizPackageAsync("test-quiz");
        Assert.True(expOk, expErr);
        Assert.NotNull(expStream);
        Assert.Equal("test-quiz.zip", fileName);

        byte[] zipBytes;
        await using (expStream)
        {
            using var ms = new MemoryStream();
            await expStream.CopyToAsync(ms);
            zipBytes = ms.ToArray();
        }

        // Verify ZIP entries contain quiz.json, all 3 media files, and en.json translation
        using (var verifyZip = new ZipArchive(new MemoryStream(zipBytes), ZipArchiveMode.Read))
        {
            var names = verifyZip.Entries.Select(e => e.FullName).ToHashSet(StringComparer.Ordinal);
            Assert.Contains("quiz.json", names);
            Assert.Contains("media/logo.svg", names);
            Assert.Contains("media/photo.png", names);
            Assert.Contains("media/subs.vtt", names);
            Assert.Contains("translations/en.json", names);
        }

        // Re-import while test-quiz already exists -> gets non-colliding slug and preserves all custom files
        var (impOk, impErr, impRes) = await repo.ImportQuizPackageAsync(new MemoryStream(zipBytes), "test-quiz.zip");
        Assert.True(impOk, impErr);
        Assert.NotNull(impRes);
        Assert.Equal("test-quiz", impRes.RenamedFromId);
        Assert.Equal("test-quiz-import", impRes.Detail.Quiz.Id);
        Assert.Equal(3, impRes.ImportedMediaCount);
        Assert.Equal(1, impRes.ImportedTranslationsCount);
        Assert.Contains("media/logo.svg", impRes.Detail.MediaFiles);
        Assert.Contains("media/photo.png", impRes.Detail.MediaFiles);
        Assert.Contains("media/subs.vtt", impRes.Detail.MediaFiles);

        var extractedPngPath = repo.ResolveMediaFilePath("test-quiz-import", "media/photo.png");
        Assert.NotNull(extractedPngPath);
        Assert.Equal(pngBytes, await File.ReadAllBytesAsync(extractedPngPath!));

        var loadedEn = repo.LoadQuiz("test-quiz-import", "en");
        Assert.NotNull(loadedEn);
        Assert.Equal("Test Quiz EN", loadedEn!.Title);
        Assert.Equal("Capital of Czechia?", loadedEn.Rounds[0].Questions[0].Text);

        // Delete original and re-import -> preserves original ID without renaming
        Assert.True(repo.DeleteQuiz("test-quiz").Success);
        var (impOk2, impErr2, impRes2) = await repo.ImportQuizPackageAsync(new MemoryStream(zipBytes), "test-quiz.zip");
        Assert.True(impOk2, impErr2);
        Assert.Null(impRes2!.RenamedFromId);
        Assert.Equal("test-quiz", impRes2.Detail.Quiz.Id);
    }

    [Fact]
    public async Task QuizPackage_ImportZip_UnwrapsFolderAndIgnoresMacOsJunk_AndSupportsLegacyJson()
    {
        var opts = Options.Create(new PubQuizOptions
        {
            QuizzesDirectory = Path.Combine(_tempRoot, "quizzes"),
            StateDirectory = Path.Combine(_tempRoot, "state")
        });
        var repo = new QuizRepository(opts, new FakeHostEnvironment(_tempRoot), NullLogger<QuizRepository>.Instance);

        var wrappedQuizJson = """
        {
          "id": "wrapped-quiz",
          "title": "Zabaleny kviz",
          "rounds": [
            {
              "roundNumber": 1,
              "title": "Kolo 1",
              "questions": [
                {
                  "id": "q1",
                  "type": "TextInput",
                  "text": "Co je na obrazku?",
                  "correctAnswer": "Kruh",
                  "media": { "type": "image", "src": "media/circle.svg", "playbackMode": "duringQuestion" }
                }
              ]
            }
          ]
        }
        """;

        using var zipMs = new MemoryStream();
        using (var archive = new ZipArchive(zipMs, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteZipText(archive, "wrapped-folder/quiz.json", wrappedQuizJson);
            WriteZipText(archive, "wrapped-folder/media/circle.svg", "<svg xmlns='http://www.w3.org/2000/svg'><circle r='5'/></svg>");
            WriteZipText(archive, "__MACOSX/wrapped-folder/._quiz.json", "junk");
            WriteZipText(archive, "wrapped-folder/.DS_Store", "junk");
        }
        zipMs.Position = 0;

        var (ok, err, res) = await repo.ImportQuizPackageAsync(zipMs, "wrapped-folder.zip");
        Assert.True(ok, err);
        Assert.Equal("wrapped-quiz", res!.Detail.Quiz.Id);
        Assert.Equal(1, res.ImportedMediaCount);
        Assert.NotNull(repo.ResolveMediaFilePath("wrapped-quiz", "media/circle.svg"));

        // Legacy standalone .json import still works seamlessly
        var legacyJson = wrappedQuizJson.Replace("wrapped-quiz", "legacy-json-quiz");
        using var jsonMs = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(legacyJson));
        var (jsonOk, jsonErr, jsonRes) = await repo.ImportQuizPackageAsync(jsonMs, "legacy.json");
        Assert.True(jsonOk, jsonErr);
        Assert.Equal("legacy-json-quiz", jsonRes!.Detail.Quiz.Id);
        Assert.Equal(0, jsonRes.ImportedMediaCount);
    }

    [Fact]
    public async Task QuizPackage_ImportZip_RejectsZipSlipDisallowedExtensionsAndMaliciousMedia()
    {
        var opts = Options.Create(new PubQuizOptions
        {
            QuizzesDirectory = Path.Combine(_tempRoot, "quizzes"),
            StateDirectory = Path.Combine(_tempRoot, "state")
        });
        var repo = new QuizRepository(opts, new FakeHostEnvironment(_tempRoot), NullLogger<QuizRepository>.Instance);

        var validQuizJson = """
        {
          "id": "bad-pkg",
          "title": "Bad Pkg",
          "rounds": [
            { "roundNumber": 1, "title": "R1", "questions": [{ "id": "q1", "type": "TextInput", "text": "Q?", "correctAnswer": "A" }] }
          ]
        }
        """;

        // 1. Zip Slip path traversal
        using (var ms = new MemoryStream())
        {
            using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                WriteZipText(archive, "quiz.json", validQuizJson);
                WriteZipText(archive, "../escape.txt", "pwned");
            }
            ms.Position = 0;
            var (ok, _, _) = await repo.ImportQuizPackageAsync(ms, "slip.zip");
            Assert.False(ok);
            Assert.False(File.Exists(Path.Combine(_tempRoot, "escape.txt")));
        }

        // 2. Disallowed extension inside media/
        using (var ms = new MemoryStream())
        {
            using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                WriteZipText(archive, "quiz.json", validQuizJson);
                WriteZipText(archive, "media/evil.html", "<script>alert(1)</script>");
            }
            ms.Position = 0;
            var (ok, _, _) = await repo.ImportQuizPackageAsync(ms, "html.zip");
            Assert.False(ok);
        }

        // 3. XSS script inside SVG media
        using (var ms = new MemoryStream())
        {
            using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                WriteZipText(archive, "quiz.json", validQuizJson);
                WriteZipText(archive, "media/xss.svg", "<svg><script>alert(1)</script></svg>");
            }
            ms.Position = 0;
            var (ok, _, _) = await repo.ImportQuizPackageAsync(ms, "xss.zip");
            Assert.False(ok);
        }

        // 4. Disguised PNG (invalid magic bytes)
        using (var ms = new MemoryStream())
        {
            using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                WriteZipText(archive, "quiz.json", validQuizJson);
                WriteZipText(archive, "media/fake.png", "<html>not a png</html>");
            }
            ms.Position = 0;
            var (ok, _, _) = await repo.ImportQuizPackageAsync(ms, "fake-png.zip");
            Assert.False(ok);
        }

        // Ensure failed imports never leave partial quiz directories or .import-* staging folders behind
        Assert.False(Directory.Exists(Path.Combine(_tempRoot, "quizzes", "bad-pkg")));
        var stagingLeftovers = Directory.GetDirectories(Path.Combine(_tempRoot, "quizzes"), ".import-*");
        Assert.Empty(stagingLeftovers);
    }

    [Fact]
    public async Task PreCountdownAudioVideoStep_PlaysMediaBeforeCountdownAndSupportsReplay()
    {
        var mediaQuiz = new QuizPackage
        {
            Id = "media-quiz",
            Title = "Mediální kvíz",
            Settings = new QuizSettings
            {
                AutoStartTimer = true,
                DefaultTimeLimitSeconds = 25,
                GracePeriodSeconds = 5,
                BasePoints = 1000,
                SpeedBonusMax = 200
            },
            Rounds =
            [
                new QuizRound
                {
                    RoundNumber = 1,
                    Title = "Hudba a video",
                    Questions =
                    [
                        new QuizQuestion
                        {
                            Id = "m-audio",
                            Type = QuestionType.MultipleChoice,
                            Text = "Poznej skladbu",
                            Options = ["Skladba A", "Skladba B", "Skladba C"],
                            CorrectAnswer = "Skladba B",
                            TimeLimitSeconds = 25,
                            Media = new MediaAttachment
                            {
                                Type = "audio",
                                Src = "media/clip.mp3",
                                PlaybackMode = "duringQuestion"
                            }
                        },
                        new QuizQuestion
                        {
                            Id = "m-video-reveal",
                            Type = QuestionType.TextInput,
                            Text = "Otázka s videem až při odhalení",
                            CorrectAnswer = "Odpověď",
                            TimeLimitSeconds = 25,
                            Media = new MediaAttachment
                            {
                                Type = "video",
                                Src = "media/reveal.mp4",
                                PlaybackMode = "onReveal"
                            }
                        },
                        new QuizQuestion
                        {
                            Id = "m-image",
                            Type = QuestionType.TextInput,
                            Text = "Obrázková otázka",
                            CorrectAnswer = "Obraz",
                            TimeLimitSeconds = 25,
                            Media = new MediaAttachment
                            {
                                Type = "image",
                                Src = "media/pic.png",
                                PlaybackMode = "duringQuestion"
                            }
                        }
                    ]
                }
            ]
        };

        Directory.CreateDirectory(Path.Combine(_tempRoot, "quizzes", "media-quiz"));
        await File.WriteAllTextAsync(
            Path.Combine(_tempRoot, "quizzes", "media-quiz", "quiz.json"),
            JsonSerializer.Serialize(mediaQuiz, new JsonSerializerOptions { WriteIndented = true }));

        var (engine, _) = CreateEngine();
        using var _d = engine;

        Assert.True((await engine.LoadQuizAsync("media-quiz")).Success);
        var (_, team, _) = await engine.JoinOrReconnectTeamAsync(engine.JoinCode, "Posluchači", "owl", "#b45309", null);
        await engine.RegisterTeamConnectionAsync(team!.Id, "conn-1");

        // 1. Audio duringQuestion MUST enter QuestionReady first even when AutoStartTimer=true
        Assert.True((await engine.StartQuestionAsync(0, 0)).Success);
        var hostBeforePlay = await engine.BuildSnapshotAsync(QuizRoles.Host);
        var screenBeforePlay = await engine.BuildSnapshotAsync(QuizRoles.Screen);
        var playerBeforePlay = await engine.BuildSnapshotAsync(QuizRoles.Player, team.Id);

        Assert.Equal(GameState.QuestionReady, hostBeforePlay.State);
        Assert.True(hostBeforePlay.CurrentQuestion!.HasPreCountdownMedia);
        Assert.False(hostBeforePlay.CurrentQuestion.IsMediaPlaying);
        Assert.Equal(0, hostBeforePlay.CurrentQuestion.MediaPlaySequence);
        Assert.NotNull(hostBeforePlay.CurrentQuestion.Media);
        Assert.Equal(["Skladba A", "Skladba B", "Skladba C"], hostBeforePlay.CurrentQuestion.Options);

        // Screen & Player do not receive during-question audio before host triggers playback
        Assert.Null(screenBeforePlay.CurrentQuestion!.Media);
        Assert.Null(playerBeforePlay.CurrentQuestion!.Media);

        // Submissions rejected before countdown starts
        var earlySubmit = await engine.SubmitAnswerAsync(team.Id, new SubmitAnswerRequest("m-audio", "s1", "Skladba B", null, false));
        Assert.False(earlySubmit.Success);

        // Even if host briefly opens Lobby QR before playing media, AdvanceNext plays media first!
        Assert.True((await engine.ShowLobbyQrAsync()).Success);
        Assert.True((await engine.AdvanceNextAsync()).Success);

        var screenPlaying = await engine.BuildSnapshotAsync(QuizRoles.Screen);
        Assert.Equal(GameState.QuestionReady, screenPlaying.State);
        Assert.True(screenPlaying.CurrentQuestion!.IsMediaPlaying);
        Assert.Equal(1, screenPlaying.CurrentQuestion.MediaPlaySequence);
        Assert.NotNull(screenPlaying.CurrentQuestion.Media);

        // Replay while still in QuestionReady increments MediaPlaySequence without starting countdown
        Assert.True((await engine.PlayQuestionMediaAsync()).Success);
        var afterReplayReady = await engine.BuildSnapshotAsync(QuizRoles.Screen);
        Assert.Equal(GameState.QuestionReady, afterReplayReady.State);
        Assert.Equal(2, afterReplayReady.CurrentQuestion!.MediaPlaySequence);

        // Next AdvanceNext starts countdown without resetting MediaPlaySequence
        Assert.True((await engine.AdvanceNextAsync()).Success);
        var activeSnap = await engine.BuildSnapshotAsync(QuizRoles.Screen);
        Assert.Equal(GameState.QuestionActive, activeSnap.State);
        Assert.True(activeSnap.CurrentQuestion!.IsMediaPlaying);
        Assert.Equal(2, activeSnap.CurrentQuestion.MediaPlaySequence);

        // Explicit replay during active countdown increments MediaPlaySequence again
        Assert.True((await engine.PlayQuestionMediaAsync()).Success);
        var replayedActive = await engine.BuildSnapshotAsync(QuizRoles.Screen);
        Assert.Equal(GameState.QuestionActive, replayedActive.State);
        Assert.Equal(3, replayedActive.CurrentQuestion!.MediaPlaySequence);

        // 2. onReveal video & duringQuestion image do NOT add an extra pre-countdown step when AutoStartTimer=true
        Assert.True((await engine.StartQuestionAsync(0, 1)).Success);
        var onRevealSnap = await engine.BuildSnapshotAsync(QuizRoles.Screen);
        Assert.Equal(GameState.QuestionActive, onRevealSnap.State);
        Assert.False(onRevealSnap.CurrentQuestion!.HasPreCountdownMedia);

        Assert.True((await engine.StartQuestionAsync(0, 2)).Success);
        var imageSnap = await engine.BuildSnapshotAsync(QuizRoles.Screen);
        Assert.Equal(GameState.QuestionActive, imageSnap.State);
        Assert.False(imageSnap.CurrentQuestion!.HasPreCountdownMedia);
    }

    [Fact]
    public async Task Jokers_AreStrictlyRestrictedToFinalRounds_AcrossOnDemandPreSelectAndMultipleFinals()
    {
        // --- Part 1: OnDemand jokers ---
        var onDemandQuiz = new QuizPackage
        {
            Id = "joker-ondemand",
            Title = "OnDemand Joker Test",
            Settings = new QuizSettings
            {
                AutoStartTimer = true,
                DefaultTimeLimitSeconds = 30,
                GracePeriodSeconds = 5,
                BasePoints = 1000,
                SpeedBonusMax = 200,
                JokerMode = JokerMode.OnDemand,
                JokerCount = 2
            },
            Rounds =
            [
                new QuizRound
                {
                    RoundNumber = 1,
                    Title = "Běžné kolo",
                    IsFinal = false,
                    PointMultiplier = 1.0,
                    Questions =
                    [
                        new QuizQuestion { Id = "r1-q1", Type = QuestionType.MultipleChoice, Text = "Q1", Options = ["A", "B"], CorrectAnswer = "A", TimeLimitSeconds = 30 }
                    ]
                },
                new QuizRound
                {
                    RoundNumber = 2,
                    Title = "Finále",
                    IsFinal = true,
                    PointMultiplier = 2.0,
                    Questions =
                    [
                        new QuizQuestion { Id = "f-q1", Type = QuestionType.MultipleChoice, Text = "F1", Options = ["A", "B"], CorrectAnswer = "A", TimeLimitSeconds = 30 },
                        new QuizQuestion { Id = "f-q2", Type = QuestionType.MultipleChoice, Text = "F2", Options = ["A", "B"], CorrectAnswer = "A", TimeLimitSeconds = 30 },
                        new QuizQuestion { Id = "f-q3", Type = QuestionType.MultipleChoice, Text = "F3", Options = ["A", "B"], CorrectAnswer = "A", TimeLimitSeconds = 30 }
                    ]
                }
            ]
        };

        Directory.CreateDirectory(Path.Combine(_tempRoot, "quizzes", "joker-ondemand"));
        await File.WriteAllTextAsync(
            Path.Combine(_tempRoot, "quizzes", "joker-ondemand", "quiz.json"),
            JsonSerializer.Serialize(onDemandQuiz, new JsonSerializerOptions { WriteIndented = true }));

        {
            var (engine, _) = CreateEngine();
            using var _d = engine;
            Assert.True((await engine.LoadQuizAsync("joker-ondemand")).Success);
            var (_, team, _) = await engine.JoinOrReconnectTeamAsync(engine.JoinCode, "Žolíci", "fox", "#059669", null);
            await engine.RegisterTeamConnectionAsync(team!.Id, "conn-j");

            // Non-final round: UseJoker=true MUST be ignored!
            await engine.StartQuestionAsync(0, 0);
            Assert.True((await engine.SubmitAnswerAsync(team.Id, new SubmitAnswerRequest("r1-q1", "s1", "A", null, UseJoker: true))).Success);

            var hostBeforeOverride = await engine.BuildSnapshotAsync(QuizRoles.Host);
            var ansNonFinal = hostBeforeOverride.HostAnswers!.Single(a => a.TeamId == team.Id);
            Assert.False(ansNonFinal.JokerUsed);
            Assert.Equal(0, ansNonFinal.JokerDelta);

            // Host override in non-final round must STILL keep JokerUsed=false and JokerDelta=0
            Assert.True((await engine.OverrideAnswerEvaluationAsync(new OverrideEvaluationRequest(team.Id, AnswerEvaluation.Wrong))).Success);
            var afterWrongOverride = (await engine.BuildSnapshotAsync(QuizRoles.Host)).HostAnswers!.Single(a => a.TeamId == team.Id);
            Assert.False(afterWrongOverride.JokerUsed);
            Assert.Equal(0, afterWrongOverride.TotalPointsAwarded);

            Assert.True((await engine.OverrideAnswerEvaluationAsync(new OverrideEvaluationRequest(team.Id, AnswerEvaluation.Correct))).Success);
            Assert.True((await engine.RevealAnswerAsync()).Success);

            var afterR1 = await engine.BuildSnapshotAsync(QuizRoles.Player, team.Id);
            Assert.Equal(2, afterR1.Self!.JokersRemaining); // untouched!
            Assert.InRange(afterR1.Self.Score, 1000, 1200); // normal 1x score, NOT doubled!

            // Final round Q1: Joker #1 Correct -> immediately decrements JokersRemaining & doubles points
            await engine.StartQuestionAsync(1, 0);
            Assert.True((await engine.SubmitAnswerAsync(team.Id, new SubmitAnswerRequest("f-q1", "s2", "A", null, UseJoker: true))).Success);

            var playerMidF1 = await engine.BuildSnapshotAsync(QuizRoles.Player, team.Id);
            Assert.Equal(1, playerMidF1.Self!.JokersRemaining);
            Assert.True(playerMidF1.Self.CurrentQuestionJokerActive);

            Assert.True((await engine.RevealAnswerAsync()).Success);
            var hostAfterF1 = await engine.BuildSnapshotAsync(QuizRoles.Host);
            var ansF1 = hostAfterF1.HostAnswers!.Single(a => a.TeamId == team.Id);
            Assert.True(ansF1.JokerUsed);
            Assert.True(ansF1.JokerDelta >= 2000);
            Assert.True(ansF1.TotalPointsAwarded >= 4000);

            // Final round Q2: Joker #2 Wrong -> -50% of 2000 = -1000 penalty, 0 jokers left
            await engine.StartQuestionAsync(1, 1);
            Assert.True((await engine.SubmitAnswerAsync(team.Id, new SubmitAnswerRequest("f-q2", "s3", "B", null, UseJoker: true))).Success);
            Assert.Equal(0, (await engine.BuildSnapshotAsync(QuizRoles.Player, team.Id)).Self!.JokersRemaining);
            Assert.True((await engine.RevealAnswerAsync()).Success);
            var ansF2 = (await engine.BuildSnapshotAsync(QuizRoles.Host)).HostAnswers!.Single(a => a.TeamId == team.Id);
            Assert.True(ansF2.JokerUsed);
            Assert.Equal(-1000, ansF2.TotalPointsAwarded);

            // Final round Q3: 0 jokers remaining -> UseJoker=true ignored
            await engine.StartQuestionAsync(1, 2);
            Assert.True((await engine.SubmitAnswerAsync(team.Id, new SubmitAnswerRequest("f-q3", "s4", "A", null, UseJoker: true))).Success);
            Assert.True((await engine.RevealAnswerAsync()).Success);
            var ansF3 = (await engine.BuildSnapshotAsync(QuizRoles.Host)).HostAnswers!.Single(a => a.TeamId == team.Id);
            Assert.False(ansF3.JokerUsed);
            Assert.Equal(0, ansF3.JokerDelta);
            Assert.InRange(ansF3.TotalPointsAwarded, 2000, 2200);
        }

        // --- Part 2: PreSelect jokers across non-final + multiple final rounds ---
        var multiFinalQuiz = new QuizPackage
        {
            Id = "joker-multi-final",
            Title = "Multi Final PreSelect",
            Settings = new QuizSettings
            {
                AutoStartTimer = true,
                BasePoints = 1000,
                SpeedBonusMax = 0,
                JokerMode = JokerMode.PreSelect,
                JokerCount = 2
            },
            Rounds =
            [
                new QuizRound
                {
                    RoundNumber = 1,
                    Title = "Obyčejné kolo",
                    IsFinal = false,
                    PointMultiplier = 1.0,
                    Questions = [new QuizQuestion { Id = "nf-q1", Type = QuestionType.MultipleChoice, Text = "NF", Options = ["A", "B"], CorrectAnswer = "A" }]
                },
                new QuizRound
                {
                    RoundNumber = 2,
                    Title = "Finále A",
                    IsFinal = true,
                    PointMultiplier = 2.0,
                    Questions =
                    [
                        new QuizQuestion { Id = "fa-q1", Type = QuestionType.MultipleChoice, Text = "FA1", Options = ["A", "B"], CorrectAnswer = "A" },
                        new QuizQuestion { Id = "fa-q2", Type = QuestionType.MultipleChoice, Text = "FA2", Options = ["A", "B"], CorrectAnswer = "A" }
                    ]
                },
                new QuizRound
                {
                    RoundNumber = 3,
                    Title = "Finále B",
                    IsFinal = true,
                    PointMultiplier = 2.0,
                    Questions =
                    [
                        new QuizQuestion { Id = "fb-q1", Type = QuestionType.MultipleChoice, Text = "FB1", Options = ["A", "B"], CorrectAnswer = "A" },
                        new QuizQuestion { Id = "fb-q2", Type = QuestionType.MultipleChoice, Text = "FB2", Options = ["A", "B"], CorrectAnswer = "A" }
                    ]
                }
            ]
        };

        Directory.CreateDirectory(Path.Combine(_tempRoot, "quizzes", "joker-multi-final"));
        await File.WriteAllTextAsync(
            Path.Combine(_tempRoot, "quizzes", "joker-multi-final", "quiz.json"),
            JsonSerializer.Serialize(multiFinalQuiz, new JsonSerializerOptions { WriteIndented = true }));

        {
            var (engine, _) = CreateEngine();
            using var _d = engine;
            Assert.True((await engine.LoadQuizAsync("joker-multi-final")).Success);
            var (_, team, _) = await engine.JoinOrReconnectTeamAsync(engine.JoinCode, "Strategové", "owl", "#1d4ed8", null);
            await engine.RegisterTeamConnectionAsync(team!.Id, "conn-s");

            // Non-final RoundIntro rejects PreSelectJokers
            await engine.StartRoundIntroAsync(0);
            Assert.False((await engine.PreSelectJokersAsync(team.Id, ["nf-q1"])).Success);

            // Final Round A Intro: question from Round B rejected; 1 question from Round A accepted
            await engine.StartRoundIntroAsync(1);
            Assert.False((await engine.PreSelectJokersAsync(team.Id, ["fb-q1"])).Success);
            Assert.True((await engine.PreSelectJokersAsync(team.Id, ["fa-q1"])).Success);
            var snapRoundAIntro = await engine.BuildSnapshotAsync(QuizRoles.Player, team.Id);
            Assert.Equal(["fa-q1"], snapRoundAIntro.Self!.PreSelectedJokerQuestionIds);
            Assert.Equal(2, snapRoundAIntro.Self.JokersRemaining); // still unspent until question is played

            // Play & reveal fa-q1 -> joker doubled (2000 * 2 = 4000) and JokersRemaining drops to 1
            await engine.StartQuestionAsync(1, 0);
            await engine.SubmitAnswerAsync(team.Id, new SubmitAnswerRequest("fa-q1", "s-fa1", "A", null, false));
            await engine.RevealAnswerAsync();
            var snapAfterFa1 = await engine.BuildSnapshotAsync(QuizRoles.Player, team.Id);
            Assert.Equal(4000, snapAfterFa1.Self!.Score);
            Assert.Equal(1, snapAfterFa1.Self.JokersRemaining);

            // Final Round B Intro: only 1 joker remains -> selecting 2 questions fails, selecting 1 succeeds!
            await engine.StartRoundIntroAsync(2);
            Assert.False((await engine.PreSelectJokersAsync(team.Id, ["fb-q1", "fb-q2"])).Success);
            Assert.True((await engine.PreSelectJokersAsync(team.Id, ["fb-q1"])).Success);

            await engine.StartQuestionAsync(2, 0);
            await engine.SubmitAnswerAsync(team.Id, new SubmitAnswerRequest("fb-q1", "s-fb1", "A", null, false));
            await engine.RevealAnswerAsync();
            var snapAfterFb1 = await engine.BuildSnapshotAsync(QuizRoles.Player, team.Id);
            Assert.Equal(8000, snapAfterFb1.Self!.Score);
            Assert.Equal(0, snapAfterFb1.Self.JokersRemaining);
        }
    }

    [Fact]
    public async Task SpectatorMode_ProvidesReadOnlyViewWithSubmittedAnswers_WithoutAffectingCaptainConnectionOrRecoveryCode()
    {
        var (engine, tokens) = CreateEngine();
        using var _d = engine;

        await engine.LoadQuizAsync("test-quiz");
        var (joinOk, team, _) = await engine.JoinOrReconnectTeamAsync(engine.JoinCode, "Sovy", "owl", "#b45309", null);
        Assert.True(joinOk);
        await engine.RegisterTeamConnectionAsync(team!.Id, "conn-leader");

        // Reject bad join code or unknown team
        var (badCodeOk, _, _) = await engine.JoinAsSpectatorAsync(new SpectatorJoinRequest("WRONG1", team.Id));
        Assert.False(badCodeOk);
        var (badTeamOk, _, _) = await engine.JoinAsSpectatorAsync(new SpectatorJoinRequest(engine.JoinCode, "non-existent"));
        Assert.False(badTeamOk);

        // Succeeds even while team captain is currently online
        var (specOk, specTeam, specErr) = await engine.JoinAsSpectatorAsync(new SpectatorJoinRequest(engine.JoinCode, team.Id));
        Assert.True(specOk, specErr);
        Assert.Equal(team.Id, specTeam!.Id);

        // Spectator JWT validates with Spectator role & teamId
        var (specJwt, _) = tokens.IssueToken(QuizRoles.Spectator, team.Id, team.Name);
        var principal = tokens.ValidateToken(specJwt);
        Assert.NotNull(principal);
        Assert.Equal(team.Id, principal!.FindFirst("teamId")?.Value);
        Assert.True(principal.IsInRole(QuizRoles.Spectator));
        Assert.False(principal.IsInRole(QuizRoles.Player));

        // Connect 2 spectators -> host tracks SpectatorCount without altering leader connectivity
        Assert.True(await engine.RegisterSpectatorConnectionAsync(team.Id, "spec-1"));
        Assert.True(await engine.RegisterSpectatorConnectionAsync(team.Id, "spec-2"));

        var hostOnline = await engine.BuildSnapshotAsync(QuizRoles.Host);
        Assert.Equal(2, hostOnline.HostTeams!.Single(t => t.TeamId == team.Id).SpectatorCount);
        Assert.True(hostOnline.HostTeams!.Single(t => t.TeamId == team.Id).IsConnected);

        // Disconnect captain -> team MUST show offline even though 2 spectators are still connected!
        await engine.UnregisterTeamConnectionAsync(team.Id, "conn-leader");
        var hostCaptainOffline = await engine.BuildSnapshotAsync(QuizRoles.Host);
        Assert.False(hostCaptainOffline.HostTeams!.Single(t => t.TeamId == team.Id).IsConnected);
        Assert.False(hostCaptainOffline.Leaderboard.Single(t => t.TeamId == team.Id).IsConnected);
        Assert.Equal(0, hostCaptainOffline.ConnectedTeamsCount);
        Assert.Equal(2, hostCaptainOffline.HostTeams!.Single(t => t.TeamId == team.Id).SpectatorCount);

        // Reconnect captain, play Q1, captain submits answer -> both Player & Spectator see submitted answer!
        await engine.RegisterTeamConnectionAsync(team.Id, "conn-leader-2");
        await engine.StartQuestionAsync(0, 0, autoStartOverride: true);
        Assert.True((await engine.SubmitAnswerAsync(team.Id, new SubmitAnswerRequest("r1-q1", "sub-1", "Praha", null, false))).Success);

        var playerSnap = await engine.BuildSnapshotAsync(QuizRoles.Player, team.Id);
        var spectatorSnap = await engine.BuildSnapshotAsync(QuizRoles.Spectator, team.Id);

        Assert.False(playerSnap.Self!.IsSpectator);
        Assert.Equal(team.RecoveryCode, playerSnap.Self.RecoveryCode);
        Assert.True(playerSnap.Self.HasSubmittedCurrentQuestion);
        Assert.Equal("Praha", playerSnap.Self.SubmittedAnswerText);

        Assert.True(spectatorSnap.Self!.IsSpectator);
        Assert.Equal(string.Empty, spectatorSnap.Self.RecoveryCode); // scrubbed for spectators!
        Assert.True(spectatorSnap.Self.HasSubmittedCurrentQuestion);
        Assert.Equal("Praha", spectatorSnap.Self.SubmittedAnswerText);
        Assert.Null(spectatorSnap.CurrentQuestion!.CorrectAnswer); // still hidden before reveal!

        // Reveal answer -> submitted answer remains visible alongside correct answer
        Assert.True((await engine.RevealAnswerAsync()).Success);
        var spectatorReveal = await engine.BuildSnapshotAsync(QuizRoles.Spectator, team.Id);
        Assert.Equal("Praha", spectatorReveal.Self!.SubmittedAnswerText);
        Assert.Equal(AnswerEvaluation.Correct, spectatorReveal.Self.LastEvaluation);
        Assert.Equal("Praha", spectatorReveal.CurrentQuestion!.CorrectAnswer);

        // Unregistering one spectator decrements count; removing team clears remaining spectators
        await engine.UnregisterSpectatorConnectionAsync(team.Id, "spec-1");
        Assert.Equal(1, (await engine.BuildSnapshotAsync(QuizRoles.Host)).HostTeams!.Single().SpectatorCount);

        Assert.True((await engine.RemoveTeamAsync(team.Id)).Success);
        Assert.Empty((await engine.BuildSnapshotAsync(QuizRoles.Host)).HostTeams!);
    }

    [Fact]
    public void HostAuth_Pbkdf2HashingBootstrapAndLegacyMigration()
    {
        var stateDir = Path.Combine(_tempRoot, "state-bootstrap");
        Directory.CreateDirectory(stateDir);
        var env = new FakeHostEnvironment(_tempRoot);

        // 1. First boot with no configured password -> generates strong password once and stores ONLY PBKDF2 hash
        var opts1 = Options.Create(new PubQuizOptions
        {
            QuizzesDirectory = Path.Combine(_tempRoot, "quizzes"),
            StateDirectory = stateDir,
            JwtSecret = "unit-test-super-secret-key-at-least-32-chars!"
        });
        var tokens1 = new JwtTokenService(opts1, env);
        var bootstrapPw = tokens1.NewlyGeneratedBootstrapPassword;
        Assert.NotNull(bootstrapPw);
        Assert.Equal(19, bootstrapPw!.Length); // XXXX-XXXX-XXXX-XXXX
        Assert.True(tokens1.VerifyHostPassword(bootstrapPw));
        Assert.False(tokens1.VerifyHostPassword("wrong-password"));

        var secretsJson = File.ReadAllText(Path.Combine(stateDir, "runtime-secrets.json"));
        Assert.Contains("pbkdf2-sha256$", secretsJson, StringComparison.Ordinal);
        Assert.DoesNotContain(bootstrapPw, secretsJson, StringComparison.Ordinal);

        // 2. Second boot -> bootstrap password is NOT printed again, but still verifies cleanly
        var tokens2 = new JwtTokenService(opts1, env);
        Assert.Null(tokens2.NewlyGeneratedBootstrapPassword);
        Assert.True(tokens2.VerifyHostPassword(bootstrapPw));

        // 3. Pre-hashed HostPasswordHash option works & invalid hash format fails fast
        var preHash = JwtTokenService.HashPassword("Correct-Horse-Battery-Staple!", iterations: 50_000);
        var optsHash = Options.Create(new PubQuizOptions
        {
            QuizzesDirectory = Path.Combine(_tempRoot, "quizzes"),
            StateDirectory = stateDir,
            HostPasswordHash = preHash,
            JwtSecret = "unit-test-super-secret-key-at-least-32-chars!"
        });
        var tokensHash = new JwtTokenService(optsHash, env);
        Assert.True(tokensHash.VerifyHostPassword("Correct-Horse-Battery-Staple!"));
        Assert.False(tokensHash.VerifyHostPassword(bootstrapPw));

        var badHashOpts = Options.Create(new PubQuizOptions
        {
            QuizzesDirectory = Path.Combine(_tempRoot, "quizzes"),
            StateDirectory = stateDir,
            HostPasswordHash = "not-a-valid-hash",
            JwtSecret = "unit-test-super-secret-key-at-least-32-chars!"
        });
        Assert.Throws<InvalidOperationException>(() => new JwtTokenService(badHashOpts, env));

        // 4. Legacy plaintext HostPin in runtime-secrets.json is automatically migrated to PBKDF2 hash
        var legacyDir = Path.Combine(_tempRoot, "state-legacy");
        Directory.CreateDirectory(legacyDir);
        var legacyFile = Path.Combine(legacyDir, "runtime-secrets.json");
        File.WriteAllText(legacyFile, """{"JwtSecret":"legacy-secret-at-least-32-characters-long!","HostPin":"654321"}""");

        var legacyOpts = Options.Create(new PubQuizOptions
        {
            QuizzesDirectory = Path.Combine(_tempRoot, "quizzes"),
            StateDirectory = legacyDir
        });
        var legacyTokens = new JwtTokenService(legacyOpts, env);
        Assert.True(legacyTokens.VerifyHostPassword("654321"));
        Assert.Null(legacyTokens.NewlyGeneratedBootstrapPassword);

        var migratedJson = File.ReadAllText(legacyFile);
        Assert.Contains("pbkdf2-sha256$", migratedJson, StringComparison.Ordinal);
        Assert.DoesNotContain("654321", migratedJson, StringComparison.Ordinal);
    }

    [Fact]
    public void HostAuth_GlobalLockoutTriggersBackoffAndResetsOnValidLogin()
    {
        var (_, tokens) = CreateEngine();
        var t0 = new DateTimeOffset(2026, 6, 1, 18, 0, 0, TimeSpan.Zero);

        // First 4 failures -> 401 without lockout
        for (var i = 0; i < 4; i++)
        {
            var fail = tokens.AuthenticateHost("wrong", nowUtc: t0.AddSeconds(i));
            Assert.False(fail.Success);
            Assert.False(fail.IsLockedOut);
        }

        // 5th failure -> triggers 15-second global lockout
        var fifth = tokens.AuthenticateHost("wrong", nowUtc: t0.AddSeconds(4));
        Assert.False(fifth.Success);
        Assert.True(fifth.IsLockedOut);
        Assert.Equal(15, fifth.RetryAfterSeconds);

        // Even the valid password is blocked during lockout
        var blocked = tokens.AuthenticateHost("123456", nowUtc: t0.AddSeconds(10));
        Assert.False(blocked.Success);
        Assert.True(blocked.IsLockedOut);
        Assert.True(blocked.RetryAfterSeconds > 0);

        // After cooldown expires -> valid password succeeds and resets streak
        var ok = tokens.AuthenticateHost("123456", nowUtc: t0.AddSeconds(20));
        Assert.True(ok.Success);
        Assert.False(ok.IsLockedOut);

        var singleFailAfterReset = tokens.AuthenticateHost("wrong", nowUtc: t0.AddSeconds(21));
        Assert.False(singleFailAfterReset.Success);
        Assert.False(singleFailAfterReset.IsLockedOut);
    }

    [Fact]
    public void HostAuth_TotpRfc6238VerificationAndReplayProtection()
    {
        // Official RFC 6238 SHA-1 test vector: ASCII "12345678901234567890"
        var rfcSecretBytes = System.Text.Encoding.ASCII.GetBytes("12345678901234567890");
        Assert.Equal("287082", JwtTokenService.ComputeTotpCode(rfcSecretBytes, 59L / 30));
        Assert.Equal("081804", JwtTokenService.ComputeTotpCode(rfcSecretBytes, 1111111109L / 30));

        // Round-trip Base32 secret + live AuthenticateHost with replay protection
        var base32Secret = JwtTokenService.GenerateTotpSecret();
        var decoded = JwtTokenService.DecodeBase32(base32Secret);
        Assert.Equal(20, decoded.Length);
        var uri = JwtTokenService.BuildTotpProvisioningUri(base32Secret, "Moderator");
        Assert.StartsWith("otpauth://totp/PubQuiz:Moderator?secret=", uri, StringComparison.Ordinal);

        var env = new FakeHostEnvironment(_tempRoot);
        var opts = Options.Create(new PubQuizOptions
        {
            QuizzesDirectory = Path.Combine(_tempRoot, "quizzes"),
            StateDirectory = Path.Combine(_tempRoot, "state"),
            HostPassword = "SuperStrongPassphrase!2026",
            HostTotpSecret = base32Secret,
            JwtSecret = "unit-test-super-secret-key-at-least-32-chars!"
        });
        var tokens = new JwtTokenService(opts, env);
        Assert.True(tokens.IsTotpEnabled);

        var now = new DateTimeOffset(2026, 6, 1, 19, 0, 10, TimeSpan.Zero);
        var step = now.ToUnixTimeSeconds() / 30;
        var validCode = JwtTokenService.ComputeTotpCode(decoded, step);

        // Missing or wrong TOTP fails even with correct password
        Assert.False(tokens.AuthenticateHost("SuperStrongPassphrase!2026", null, now).Success);
        Assert.False(tokens.AuthenticateHost("SuperStrongPassphrase!2026", "000000", now).Success);

        // Valid password + valid TOTP succeeds once
        Assert.True(tokens.AuthenticateHost("SuperStrongPassphrase!2026", validCode, now).Success);

        // Replaying the exact same TOTP code within the same 30s window is blocked!
        Assert.False(tokens.AuthenticateHost("SuperStrongPassphrase!2026", validCode, now.AddSeconds(5)).Success);

        // Next 30s step succeeds cleanly
        var nextNow = now.AddSeconds(30);
        var nextCode = JwtTokenService.ComputeTotpCode(decoded, nextNow.ToUnixTimeSeconds() / 30);
        Assert.True(tokens.AuthenticateHost("SuperStrongPassphrase!2026", nextCode, nextNow).Success);
    }

    [Fact]
    public void ScreenDevicePairing_ApproveOnceAndConsumeCleanly()
    {
        var (_, tokens) = CreateEngine();

        var pairReq = tokens.CreateScreenPairingRequest(TimeSpan.FromMinutes(5));
        Assert.Equal(6, pairReq.PairingCode.Length);
        Assert.False(string.IsNullOrWhiteSpace(pairReq.RequestId));

        // Before host approval -> pending, no token issued
        var pending = tokens.PollScreenPairingStatus(pairReq.RequestId);
        Assert.Equal("pending", pending.Status);
        Assert.Null(pending.Auth);

        // Wrong code fails
        var (badOk, _) = tokens.ApproveScreenPairingRequest("ZZZZZZ");
        Assert.False(badOk);

        // Valid code (even formatted with hyphen & lowercase) succeeds
        var formatted = $"{pairReq.PairingCode[..3]}-{pairReq.PairingCode[3..]}".ToLowerInvariant();
        var (ok, err) = tokens.ApproveScreenPairingRequest(formatted);
        Assert.True(ok, err);

        // Duplicate approval of already-approved code is rejected
        var (dupOk, _) = tokens.ApproveScreenPairingRequest(pairReq.PairingCode);
        Assert.False(dupOk);

        // First poll receives valid Screen JWT
        var approved = tokens.PollScreenPairingStatus(pairReq.RequestId);
        Assert.Equal("approved", approved.Status);
        Assert.NotNull(approved.Auth);
        Assert.Equal(QuizRoles.Screen, approved.Auth!.Role);
        var principal = tokens.ValidateToken(approved.Auth.Token);
        Assert.NotNull(principal);
        Assert.True(principal!.IsInRole(QuizRoles.Screen));

        // Second poll returns expired (single delivery!)
        var consumed = tokens.PollScreenPairingStatus(pairReq.RequestId);
        Assert.Equal("expired", consumed.Status);
        Assert.Null(consumed.Auth);

        // Expired request cannot be approved or polled
        var expiredReq = tokens.CreateScreenPairingRequest(TimeSpan.FromMilliseconds(-1));
        Assert.False(tokens.ApproveScreenPairingRequest(expiredReq.PairingCode).Success);
        Assert.Equal("expired", tokens.PollScreenPairingStatus(expiredReq.RequestId).Status);
    }

    [Fact]
    public async Task Leaderboard_ReportsCompletedRoundDeltaAndWholeRoundRankChange()
    {
        var (engine, _) = CreateEngine();
        using var _d = engine;

        await engine.LoadQuizAsync("test-quiz");
        var (_, teamA, _) = await engine.JoinOrReconnectTeamAsync(engine.JoinCode, "Alfa", "owl", "#b45309", null);
        var (_, teamB, _) = await engine.JoinOrReconnectTeamAsync(engine.JoinCode, "Beta", "fox", "#059669", null);
        await engine.RegisterTeamConnectionAsync(teamA!.Id, "conn-a");
        await engine.RegisterTeamConnectionAsync(teamB!.Id, "conn-b");

        // Round 1 (2 questions): Team A answers BOTH correctly, Team B answers only Q1 correctly
        await engine.StartQuestionAsync(0, 0, autoStartOverride: true);
        await engine.SubmitAnswerAsync(teamA.Id, new SubmitAnswerRequest("r1-q1", "s1", "Praha", null, false));
        await engine.SubmitAnswerAsync(teamB.Id, new SubmitAnswerRequest("r1-q1", "s2", "Praha", null, false));
        await engine.RevealAnswerAsync();
        var afterR1Q1 = await engine.BuildSnapshotAsync(QuizRoles.Screen);
        var q1ScoreA = afterR1Q1.Leaderboard.Single(e => e.TeamId == teamA.Id).Score;

        await engine.StartQuestionAsync(0, 1, autoStartOverride: true);
        await engine.SubmitAnswerAsync(teamA.Id, new SubmitAnswerRequest("r1-q2", "s3", "Jaroslav Hašek", null, false));
        await engine.SubmitAnswerAsync(teamB.Id, new SubmitAnswerRequest("r1-q2", "s4", "Špatně", null, false));
        await engine.RevealAnswerAsync();

        await engine.ShowLeaderboardAsync();
        var lbAfterR1 = await engine.BuildSnapshotAsync(QuizRoles.Screen);
        var entryA1 = lbAfterR1.Leaderboard.Single(e => e.TeamId == teamA.Id);
        var entryB1 = lbAfterR1.Leaderboard.Single(e => e.TeamId == teamB.Id);

        // LastRoundDelta MUST equal the entire Round 1 total (Q1 + Q2), NOT just Q2's LastQuestionDelta!
        Assert.Equal(entryA1.Score, entryA1.LastRoundDelta);
        Assert.True(entryA1.LastRoundDelta > entryA1.LastQuestionDelta);
        Assert.Equal(q1ScoreA + entryA1.LastQuestionDelta, entryA1.LastRoundDelta);
        Assert.Equal(entryB1.Score, entryB1.LastRoundDelta);
        Assert.Equal(0, entryB1.LastQuestionDelta);
        Assert.True(entryB1.LastRoundDelta > 0);
        Assert.Equal(1, entryA1.Rank);
        Assert.Equal(2, entryB1.Rank);

        // Entering Round 2 Intro (before Round 2 has any scored questions) still preserves Round 1 delta
        await engine.StartRoundIntroAsync(1);
        var introR2 = await engine.BuildSnapshotAsync(QuizRoles.Screen);
        Assert.Equal(entryA1.LastRoundDelta, introR2.Leaderboard.Single(e => e.TeamId == teamA.Id).LastRoundDelta);

        // Round 2 (Final, 2x multiplier): Team B answers Q1 correctly (2200) and overtakes Team A (0)
        await engine.StartQuestionAsync(1, 0, autoStartOverride: true);
        await engine.SubmitAnswerAsync(teamA.Id, new SubmitAnswerRequest("f-q1", "s5", "B", null, false));
        await engine.SubmitAnswerAsync(teamB.Id, new SubmitAnswerRequest("f-q1", "s6", "A", null, false));
        await engine.RevealAnswerAsync();
        await engine.ShowLeaderboardAsync();

        var lbAfterR2 = await engine.BuildSnapshotAsync(QuizRoles.Screen);
        var entryA2 = lbAfterR2.Leaderboard.Single(e => e.TeamId == teamA.Id);
        var entryB2 = lbAfterR2.Leaderboard.Single(e => e.TeamId == teamB.Id);

        Assert.Equal(0, entryA2.LastRoundDelta);
        Assert.Equal(entryB2.Score - entryB1.Score, entryB2.LastRoundDelta);
        // Whole-round rank movement: Beta climbed from #2 -> #1, Alfa dropped from #1 -> #2
        Assert.Equal(2, entryB2.PreviousRank);
        Assert.Equal(1, entryB2.Rank);
        Assert.Equal(1, entryA2.PreviousRank);
        Assert.Equal(2, entryA2.Rank);
    }

    private static void WriteZipText(ZipArchive archive, string entryName, string content)
    {
        var entry = archive.CreateEntry(entryName);
        using var writer = new StreamWriter(entry.Open());
        writer.Write(content);
    }

    private static Microsoft.AspNetCore.Http.IFormFile CreateFormFile(string fileName, string content)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(content);
        var stream = new MemoryStream(bytes);
        return new Microsoft.AspNetCore.Http.FormFile(stream, 0, bytes.Length, "file", fileName);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    private sealed class FakeHostEnvironment(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "PubQuiz.Tests";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class NoopHubContext : IHubContext<QuizHub>
    {
        public IHubClients Clients { get; } = new NoopHubClients();
        public IGroupManager Groups => throw new NotImplementedException();

        private sealed class NoopHubClients : IHubClients
        {
            private static readonly IClientProxy Proxy = new NoopProxy();
            public IClientProxy All => Proxy;
            public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => Proxy;
            public IClientProxy Client(string connectionId) => Proxy;
            public IClientProxy Clients(IReadOnlyList<string> connectionIds) => Proxy;
            public IClientProxy Group(string groupName) => Proxy;
            public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => Proxy;
            public IClientProxy Groups(IReadOnlyList<string> groupNames) => Proxy;
            public IClientProxy User(string userId) => Proxy;
            public IClientProxy Users(IReadOnlyList<string> userIds) => Proxy;
        }

        private sealed class NoopProxy : IClientProxy
        {
            public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default) => Task.CompletedTask;
        }
    }
}
