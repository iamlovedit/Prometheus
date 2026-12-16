using System.ComponentModel;
using System.Threading.Channels;
using Moq;
using Prometheus.Core.Models;
using Prometheus.Services;
using Prometheus.Services.Client;
using Prometheus.Services.Interfaces;
using Prometheus.Services.Interfaces.Client;
using Serilog;
using Xunit;

namespace Prometheus.Modules.ModuleName.Tests.Services
{
    [Collection(GlobalSerilogCollection.CollectionName)]
    public class MatchServiceAramSwapTests
    {
        [Theory]
        [InlineData("ARAM", 450, true)]
        [InlineData("ARAM", 450, false)]
        [InlineData("KIWI", 3270, false)]
        public async Task AramBenchSwap_WhenAcceptedRequestHasNoEffect_RecoversWithOrWithoutToggle(
            string mode, int queue, bool toggle)
        {
            var bench = CreateChampionSelect(99, [55]);
            var context = CreateContext(CreateGameflowSession(mode, queue, 12), bench, [55]);
            var secondRequest = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var requests = 0;
            context.GameService.Setup(service =>
                    service.SwapAramBenchChampionAsync(55, It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    if (Interlocked.Increment(ref requests) == 2)
                    {
                        secondRequest.TrySetResult();
                    }

                    return Task.CompletedTask;
                });

            try
            {
                await context.Service.StartAsync();
                context.Publish("/lol-champ-select/v1/session", bench);
                Assert.Equal(1, Volatile.Read(ref requests));
                if (toggle)
                {
                    context.SetAutoSwap(false);
                    context.SetAutoSwap(true);
                }

                await secondRequest.Task.WaitAsync(TimeSpan.FromSeconds(2));
                context.Publish("/lol-champ-select/v1/session", CreateChampionSelect(55, [99]));
                Assert.Equal(55, context.Service.Current.ChampionSelect.MyTeam[0].ChampionId);
                Assert.Equal(2, Volatile.Read(ref requests));
            }
            finally
            {
                await context.Service.StopAsync();
            }
        }

        [Theory]
        [InlineData(450, "ARAM", GameModeKind.Aram)]
        [InlineData(2400, "ARAM", GameModeKind.HextechAram)]
        [InlineData(3270, "KIWI", GameModeKind.HextechAram)]
        public async Task AramBenchSwap_WhenOnlyNestedGameflowQueueArrives_SwapsBenchTarget(
            int queueId, string gameMode, GameModeKind expectedMode)
        {
            var context = CreateContext(
                CreateGameflowSession("", 0, 0),
                CreateChampionSelect(99, [133, 55]),
                [55, 133, 421]);

            await context.Service.StartAsync();
            context.Publish("/lol-gameflow/v1/session", new
            {
                phase = "ChampSelect",
                gameData = new { queue = new { id = queueId, gameMode, mapId = 12 } }
            });

            var snapshot = context.Service.Current;
            Assert.Equal(expectedMode, GameModeResolver.Classify(snapshot));
            Assert.Equal(queueId, GameModeResolver.ResolveQueueId(snapshot));
            context.GameService.Verify(service =>
                service.SwapAramBenchChampionAsync(
                    55, It.IsAny<CancellationToken>()), Times.Once);

            await context.Service.StopAsync();
        }

        [Fact]
        public async Task AramBenchSwap_WhenQueueIsInitiallyMissing_RechecksModeBeforeSwapping()
        {
            var context = CreateContext(null, CreateChampionSelect(99, [55]), [55]);
            var delayedSession = new TaskCompletionSource<GameflowSessionSnapshot>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            context.GameService.SetupSequence(service =>
                    service.GetGameflowSessionSnapshotAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync((GameflowSessionSnapshot)null)
                .Returns(delayedSession.Task);

            await context.Service.StartAsync();
            context.GameService.Verify(service =>
                service.SwapAramBenchChampionAsync(
                    It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
            delayedSession.SetResult(CreateGameflowSession("KIWI", 3270, 12));

            Assert.Equal(55, await context.SwapRequested.Task.WaitAsync(TimeSpan.FromSeconds(2)));
            context.GameService.Verify(service =>
                service.GetGameflowSessionSnapshotAsync(It.IsAny<CancellationToken>()),
                Times.Exactly(2));
            await context.Service.StopAsync();
        }

        [Fact]
        public async Task AramBenchSwap_WhenBenchArrivesBeforeHttpIsReady_SwapsAfterInitialization()
        {
            var session = CreateGameflowSession("ARAM", 450, 12);
            var bench = CreateChampionSelect(99, [55]);
            var context = CreateContext(session, bench, [55]);
            context.LeagueClient.Setup(client => client.StartAsync(It.IsAny<CancellationToken>()))
                .Callback(() =>
                {
                    context.Publish("/lol-gameflow/v1/session", session);
                    context.Publish("/lol-champ-select/v1/session", bench);
                })
                .ReturnsAsync(true);

            await context.Service.StartAsync();

            context.GameService.Verify(service =>
                service.SwapAramBenchChampionAsync(55, It.IsAny<CancellationToken>()), Times.Once);
            await context.Service.StopAsync();
        }

        [Fact]
        public async Task AramBenchSwap_WhenOlderHttpRefreshFinishes_PreservesNewerBenchAndMode()
        {
            var context = CreateContext(
                CreateGameflowSession("", 0, 0),
                CreateChampionSelect(99, []),
                [55]);
            var delayedBench = new TaskCompletionSource<ChampionSelectSnapshot>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            context.GameService.Setup(service =>
                    service.GetChampionSelectSnapshotAsync(It.IsAny<CancellationToken>()))
                .Returns(delayedBench.Task);

            var start = context.Service.StartAsync();
            context.Publish("/lol-gameflow/v1/session", CreateGameflowSession("ARAM", 450, 12));
            context.Publish("/lol-champ-select/v1/session", CreateChampionSelect(99, [55]));
            delayedBench.SetResult(CreateChampionSelect(99, []));
            await start;

            var snapshot = context.Service.Current;
            Assert.True(GameModeResolver.IsAram(snapshot));
            Assert.Equal(55, Assert.Single(snapshot.ChampionSelect.BenchChampions).ChampionId);
            context.GameService.Verify(service =>
                service.SwapAramBenchChampionAsync(
                    55, It.IsAny<CancellationToken>()), Times.Once);

            await context.Service.StopAsync();
        }

        [Fact]
        public async Task AramBenchSwap_WhenOtherBenchSlotsChange_DoesNotRestartPendingSwap()
        {
            var context = CreateContext(
                CreateGameflowSession("KIWI", 3270, 12),
                CreateChampionSelect(99, [55, 22]),
                [55]);
            var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationToken requestToken = default;
            context.GameService.Setup(service =>
                    service.SwapAramBenchChampionAsync(55, It.IsAny<CancellationToken>()))
                .Returns((int _, CancellationToken token) =>
                {
                    requestToken = token;
                    return pending.Task.WaitAsync(token);
                });

            await context.Service.StartAsync();
            context.Publish("/lol-champ-select/v1/session", CreateChampionSelect(99, [103, 55]));
            context.Publish("/lol-lobby/v2/lobby", new { gameConfig = new { queueId = 2400 } });

            context.GameService.Verify(service =>
                service.SwapAramBenchChampionAsync(55, It.IsAny<CancellationToken>()), Times.Once);
            Assert.False(requestToken.IsCancellationRequested);
            pending.SetResult();
            await context.Service.StopAsync();
        }

        [Fact]
        public async Task AramBenchSwap_WhenFailedTargetDisappears_UsesNextPreferenceFromFreshBench()
        {
            var original = CreateChampionSelect(99, [55, 133]);
            var context = CreateContext(
                CreateGameflowSession("KIWI", 3270, 12), original, [55, 133]);
            context.GameService.SetupSequence(service =>
                    service.GetChampionSelectSnapshotAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(original)
                .ReturnsAsync(CreateChampionSelect(99, [133]));
            context.GameService.Setup(service =>
                    service.SwapAramBenchChampionAsync(55, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new HttpRequestException());

            await context.Service.StartAsync();
            var fallback = await context.SwapRequested.Task.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal(133, fallback);
            context.GameService.Verify(service =>
                service.SwapAramBenchChampionAsync(55, It.IsAny<CancellationToken>()), Times.Once);
            context.GameService.Verify(service =>
                service.SwapAramBenchChampionAsync(133, It.IsAny<CancellationToken>()), Times.Once);
            await context.Service.StopAsync();
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AramBenchSwap_WhenPhaseEndsOrPreferredChampionAcquired_CancelsRetry(
            bool endPhase)
        {
            var context = CreateContext(
                CreateGameflowSession("ARAM", 450, 12),
                CreateChampionSelect(99, [55]),
                [55, 133]);
            CancellationToken swapToken = default;
            context.GameService.Setup(service =>
                    service.SwapAramBenchChampionAsync(55, It.IsAny<CancellationToken>()))
                .Callback<int, CancellationToken>((_, token) => swapToken = token)
                .ThrowsAsync(new HttpRequestException());

            await context.Service.StartAsync();
            if (endPhase)
            {
                context.Publish("/lol-gameflow/v1/gameflow-phase", "GameStart");
            }
            else
            {
                context.Publish("/lol-champ-select/v1/session", CreateChampionSelect(133, [55]));
            }

            Assert.True(swapToken.IsCancellationRequested);
            context.GameService.Verify(service =>
                service.SwapAramBenchChampionAsync(
                    It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
            await context.Service.StopAsync();
        }

        [Fact]
        public async Task AramBenchSwap_UsesPreferredListOrderInsteadOfBenchOrder()
        {
            var context = CreateContext(
                CreateGameflowSession("ARAM", 450, 12),
                CreateChampionSelect(99, [103, 22]),
                [22, 103]);

            await context.Service.StartAsync();
            var championId = await context.SwapRequested.Task.WaitAsync(
                TimeSpan.FromSeconds(2));

            Assert.Equal(22, championId);
            context.GameService.Verify(service =>
                service.SwapAramBenchChampionAsync(
                    22, It.IsAny<CancellationToken>()), Times.Once);

            await context.Service.StopAsync();
        }

        [Fact]
        public async Task AramBenchSwap_WhenInitialChampionSelectIsIncomplete_RefreshesUntilReady()
        {
            var incompleteChampionSelect = CreateChampionSelect(0, []);
            var readyChampionSelect = CreateChampionSelect(99, [22]);
            var context = CreateContext(
                CreateGameflowSession("ARAM", GameQueueIds.Aram, 12),
                incompleteChampionSelect,
                [22]);
            context.GameService.SetupSequence(service =>
                    service.GetChampionSelectSnapshotAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(incompleteChampionSelect)
                .ReturnsAsync(readyChampionSelect);

            await context.Service.StartAsync();
            var championId = await context.SwapRequested.Task.WaitAsync(
                TimeSpan.FromSeconds(2));

            Assert.Equal(22, championId);
            context.GameService.Verify(service =>
                service.GetChampionSelectSnapshotAsync(It.IsAny<CancellationToken>()),
                Times.AtLeast(2));
            context.GameService.Verify(service =>
                service.SwapAramBenchChampionAsync(
                    22, It.IsAny<CancellationToken>()), Times.Once);

            await context.Service.StopAsync();
        }

        [Theory]
        [InlineData("CLASSIC", GameQueueIds.HextechAram, 0)]
        [InlineData("KIWI", GameQueueIds.HextechAramGameflow, 0)]
        [InlineData("KIWI", 0, 0)]
        public async Task AramBenchSwap_InHextechAram_SwapsPreferredChampion(
            string gameMode,
            int queueId,
            int mapId)
        {
            var context = CreateContext(
                CreateGameflowSession(gameMode, queueId, mapId),
                CreateChampionSelect(99, [22]),
                [22]);

            await context.Service.StartAsync();
            var championId = await context.SwapRequested.Task.WaitAsync(
                TimeSpan.FromSeconds(2));

            Assert.Equal(22, championId);
            context.GameService.Verify(service =>
                service.SwapAramBenchChampionAsync(
                    22, It.IsAny<CancellationToken>()), Times.Once);

            await context.Service.StopAsync();
        }

        [Fact]
        public async Task AramBenchSwap_WhenHextechQueueArrivesFromLobby_ReevaluatesAutomation()
        {
            var context = CreateContext(
                CreateGameflowSession("CLASSIC", 0, 0),
                CreateChampionSelect(99, [22]),
                [22]);

            await context.Service.StartAsync();
            var handler = context.Subscriptions["/lol-lobby/v2/lobby"];
            handler(new OnWebsocketEventArgs
            {
                Data = new LobbySnapshot
                {
                    GameConfig = new LobbyGameConfiguration
                    {
                        QueueId = GameQueueIds.HextechAramGameflow,
                        GameMode = "KIWI"
                    }
                },
                EventType = "Update",
                Uri = "/lol-lobby/v2/lobby"
            });

            var championId = await context.SwapRequested.Task.WaitAsync(
                TimeSpan.FromSeconds(2));

            Assert.Equal(22, championId);
            await context.Service.StopAsync();
        }

        [Fact]
        public async Task AramBenchSwap_WhenHextechQueueArrivesFromMatchmaking_ReevaluatesAutomation()
        {
            var context = CreateContext(
                CreateGameflowSession("CLASSIC", 0, 0),
                CreateChampionSelect(99, [22]),
                [22]);

            await context.Service.StartAsync();
            var handler = context.Subscriptions["/lol-matchmaking/v1/search"];
            handler(new OnWebsocketEventArgs
            {
                Data = new MatchmakingSnapshot
                {
                    Queue = new MatchmakingQueue
                    {
                        Id = GameQueueIds.HextechAramGameflow
                    }
                },
                EventType = "Update",
                Uri = "/lol-matchmaking/v1/search"
            });

            var championId = await context.SwapRequested.Task.WaitAsync(
                TimeSpan.FromSeconds(2));

            Assert.Equal(22, championId);
            await context.Service.StopAsync();
        }

        [Fact]
        public async Task AramBenchSwap_WhenCurrentChampionIsPreferred_DoesNotSwap()
        {
            var context = CreateContext(
                CreateGameflowSession("ARAM", 450, 12),
                CreateChampionSelect(103, [22]),
                [22, 103]);

            await context.Service.StartAsync();
            await Task.Delay(350);

            context.GameService.Verify(service =>
                service.SwapAramBenchChampionAsync(
                    It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
            context.GameService.Verify(service =>
                service.GetChampionSelectSnapshotAsync(It.IsAny<CancellationToken>()),
                Times.Once);

            await context.Service.StopAsync();
        }

        [Fact]
        public async Task AramBenchSwap_InNonAramChampionSelect_DoesNotSwap()
        {
            var context = CreateContext(
                CreateGameflowSession("CLASSIC", 420, 11),
                CreateChampionSelect(99, [22]),
                [22]);

            await context.Service.StartAsync();
            await Task.Delay(100);

            context.GameService.Verify(service =>
                service.SwapAramBenchChampionAsync(
                    It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);

            await context.Service.StopAsync();
        }

        [Fact]
        public async Task AramBenchSwap_RepeatedIdenticalBenchEvents_DoNotDuplicateRequest()
        {
            var championSelect = CreateChampionSelect(99, [22]);
            var context = CreateContext(
                CreateGameflowSession("ARAM", 450, 12),
                championSelect,
                [22]);

            await context.Service.StartAsync();
            await context.SwapRequested.Task.WaitAsync(TimeSpan.FromSeconds(2));

            var handler = context.Subscriptions["/lol-champ-select/v1/session"];
            handler(new OnWebsocketEventArgs
            {
                Data = championSelect,
                EventType = "Update",
                Uri = "/lol-champ-select/v1/session"
            });
            handler(new OnWebsocketEventArgs
            {
                Data = championSelect,
                EventType = "Update",
                Uri = "/lol-champ-select/v1/session"
            });
            await Task.Delay(100);

            context.GameService.Verify(service =>
                service.SwapAramBenchChampionAsync(
                    22, It.IsAny<CancellationToken>()), Times.Once);

            await context.Service.StopAsync();
        }

        [Fact]
        public async Task AramBenchSwap_WhenWebsocketConfirmsBeforeResponse_StopsAfterOneRequest()
        {
            using var results = new SwapResults();
            var context = CreateContext(
                CreateGameflowSession("KIWI", 3270, 12), CreateChampionSelect(99, [55]), [55]);
            var response = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            context.GameService.Setup(service =>
                    service.SwapAramBenchChampionAsync(55, It.IsAny<CancellationToken>()))
                .Returns((int _, CancellationToken token) => response.Task.WaitAsync(token));

            try
            {
                await context.Service.StartAsync();
                context.Publish("/lol-champ-select/v1/session", CreateChampionSelect(55, [99]));
                response.SetResult();
                var entry = await results.NextAsync();
                Assert.Equal("Succeeded", entry.Outcome);
                Assert.Equal("1", entry.GetPropertyValue("AttemptCount"));
                context.GameService.Verify(service =>
                    service.SwapAramBenchChampionAsync(55, It.IsAny<CancellationToken>()), Times.Once);
                context.GameService.Verify(service =>
                    service.GetChampionSelectSnapshotAsync(It.IsAny<CancellationToken>()), Times.Once);
            }
            finally
            {
                await context.Service.StopAsync();
            }
        }

        [Fact]
        public async Task AramBenchSwap_WhenTargetRemainsAfterRetries_AllowsOneMoreBenchEvent()
        {
            using var results = new SwapResults();
            var bench = CreateChampionSelect(99, [55]);
            var context = CreateContext(CreateGameflowSession("ARAM", 450, 12), bench, [55]);

            try
            {
                await context.Service.StartAsync();
                var initial = await results.NextAsync();
                Assert.Equal("Failed", initial.Outcome);
                Assert.Equal("5", initial.GetPropertyValue("AttemptCount"));

                context.Publish("/lol-lobby/v2/lobby", new { gameConfig = new { queueId = 450 } });
                context.GameService.Verify(service =>
                    service.SwapAramBenchChampionAsync(55, It.IsAny<CancellationToken>()),
                    Times.Exactly(5));
                context.Publish("/lol-champ-select/v1/session", bench);
                context.Publish("/lol-champ-select/v1/session", bench);
                var recovery = await results.NextAsync();
                Assert.Equal("Failed", recovery.Outcome);
                Assert.Equal("1", recovery.GetPropertyValue("AttemptCount"));

                context.Publish("/lol-champ-select/v1/session", bench);
                context.GameService.Verify(service =>
                    service.SwapAramBenchChampionAsync(55, It.IsAny<CancellationToken>()),
                    Times.Exactly(6));
            }
            finally
            {
                await context.Service.StopAsync();
            }
        }

        [Fact]
        public async Task AramBenchSwap_WhenBenchRecoversWithoutEvents_RetriesAndLogsOneResult()
        {
            using var results = new SwapResults();
            var bench = CreateChampionSelect(99, [22]);
            var context = CreateContext(
                CreateGameflowSession("ARAM", GameQueueIds.Aram, 12), bench, [22]);
            context.GameService.Setup(service =>
                    service.GetChampionSelectSnapshotAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => bench);
            context.GameService.SetupSequence(service =>
                    service.SwapAramBenchChampionAsync(22, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new HttpRequestException())
                .ThrowsAsync(new HttpRequestException())
                .ThrowsAsync(new HttpRequestException())
                .Returns(() =>
                {
                    bench = CreateChampionSelect(22, [99]);
                    return Task.CompletedTask;
                });

            try
            {
                await context.Service.StartAsync();
                var entry = await results.NextAsync();

                Assert.Equal(22, context.Service.Current.ChampionSelect.MyTeam[0].ChampionId);
                Assert.Equal("Automation", entry.Origin);
                Assert.Equal("Succeeded", entry.Outcome);
                Assert.Equal("22", entry.GetPropertyValue("ChampionId"));
                Assert.Equal("4", entry.GetPropertyValue("AttemptCount"));
                Assert.Single(results.Entries);
                context.GameService.Verify(service =>
                    service.SwapAramBenchChampionAsync(
                        22, It.IsAny<CancellationToken>()), Times.Exactly(4));
            }
            finally
            {
                await context.Service.StopAsync();
            }
        }

        private static TestContext CreateContext(
            GameflowSessionSnapshot gameflowSession,
            ChampionSelectSnapshot championSelect,
            IReadOnlyList<int> preferredChampionIds)
        {
            var context = new TestContext();
            context.LeagueClient.SetupGet(client => client.Connected).Returns(true);
            context.LeagueClient.SetupGet(client => client.Port).Returns("2999");
            context.LeagueClient.SetupGet(client => client.Token).Returns("test-token");
            context.LeagueClient.SetupGet(client => client.ProcessId).Returns(1234);
            context.LeagueClient.Setup(client =>
                    client.StartAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            context.LeagueClient.Setup(client =>
                    client.StopAsync(It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            context.LeagueClient.Setup(client => client.Subscribe(
                    It.IsAny<string>(), It.IsAny<Action<OnWebsocketEventArgs>>()))
                .Callback<string, Action<OnWebsocketEventArgs>>((uri, handler) =>
                    context.Subscriptions[uri] = handler);

            context.HttpService.SetupGet(service => service.IsInitialized)
                .Returns(() => context.HttpInitialized);
            context.HttpService.Setup(service =>
                    service.Initialize(It.IsAny<int>(), It.IsAny<string>()))
                .Callback(() => context.HttpInitialized = true);
            context.HttpService.Setup(service => service.Reset())
                .Callback(() => context.HttpInitialized = false);

            context.GameService.Setup(service =>
                    service.GetGameflowPhaseAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync("ChampSelect");
            context.GameService.Setup(service =>
                    service.GetGameflowSessionSnapshotAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(gameflowSession);
            context.GameService.Setup(service =>
                    service.GetLobbySnapshotAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync((LobbySnapshot)null);
            context.GameService.Setup(service =>
                    service.GetMatchmakingSnapshotAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync((MatchmakingSnapshot)null);
            context.GameService.Setup(service =>
                    service.GetReadyCheckSnapshotAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync((ReadyCheckSnapshot)null);
            context.GameService.Setup(service =>
                    service.GetChampionSelectSnapshotAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(championSelect);
            context.GameService.Setup(service =>
                    service.GetPostGameSnapshotAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync((PostGameSnapshot)null);
            context.GameService.Setup(service =>
                    service.SwapAramBenchChampionAsync(
                        It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .Callback<int, CancellationToken>((championId, _) =>
                    context.SwapRequested.TrySetResult(championId))
                .Returns(Task.CompletedTask);

            context.SummonerService.Setup(service =>
                    service.GetCurrentSummoner(It.IsAny<CancellationToken>()))
                .ReturnsAsync((SummonerAccount)null);

            context.AutomationSettings.SetupGet(settings =>
                settings.AutoAcceptReadyCheck).Returns(false);
            context.AutomationSettings.SetupGet(settings =>
                settings.AutoReconnect).Returns(false);
            context.AutomationSettings.SetupProperty(settings =>
                settings.AutoSwapAramBench, true);
            context.AutomationSettings.SetupGet(settings =>
                settings.PreferredAramChampionIds).Returns(preferredChampionIds);

            context.Service = new MatchService(
                context.LeagueClient.Object,
                context.HttpService.Object,
                context.GameService.Object,
                context.SummonerService.Object,
                context.GameResourceManager.Object,
                context.AutomationSettings.Object);
            return context;
        }

        private static GameflowSessionSnapshot CreateGameflowSession(
            string gameMode,
            int queueId,
            int mapId)
        {
            return new GameflowSessionSnapshot
            {
                Phase = "ChampSelect",
                GameData = new GameflowGameData
                {
                    GameMode = gameMode,
                    QueueId = queueId,
                    MapId = mapId
                }
            };
        }

        private static ChampionSelectSnapshot CreateChampionSelect(
            int currentChampionId,
            IReadOnlyList<int> benchChampionIds)
        {
            return new ChampionSelectSnapshot
            {
                BenchEnabled = true,
                LocalPlayerCellId = 1,
                MyTeam =
                [
                    new ChampionSelectTeamMemberSnapshot
                    {
                        CellId = 1,
                        ChampionId = currentChampionId
                    }
                ],
                BenchChampions = benchChampionIds
                    .Select(championId => new ChampionSelectBenchChampionSnapshot
                    {
                        ChampionId = championId
                    })
                    .ToList()
            };
        }

        private sealed class SwapResults : IDisposable
        {
            private readonly ILogger _previous = Log.Logger;
            private readonly Serilog.Core.Logger _logger;
            private readonly LogHistoryService _history = new(20);
            private readonly Channel<LogEntry> _entries = Channel.CreateUnbounded<LogEntry>();

            public SwapResults()
            {
                _history.EntryLogged += (_, args) =>
                {
                    if (args.Entry.EventName == "champ_select.bench.swap")
                    {
                        _entries.Writer.TryWrite(args.Entry);
                    }
                };
                _logger = new LoggerConfiguration().WriteTo.Sink(_history.Sink).CreateLogger();
                Log.Logger = _logger;
            }

            public IEnumerable<LogEntry> Entries =>
                _history.GetSnapshot().Where(entry => entry.EventName == "champ_select.bench.swap");

            public Task<LogEntry> NextAsync() =>
                _entries.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

            public void Dispose()
            {
                Log.Logger = _previous;
                _logger.Dispose();
            }
        }

        private sealed class TestContext
        {
            public Mock<ILeagueClient> LeagueClient { get; } = new();

            public Mock<IHttpService> HttpService { get; } = new();

            public Mock<IGameService> GameService { get; } = new();

            public Mock<ISummonerService> SummonerService { get; } = new();

            public Mock<IGameResourceManager> GameResourceManager { get; } = new();

            public Mock<IGameAutomationSettings> AutomationSettings { get; } = new();

            public Dictionary<string, Action<OnWebsocketEventArgs>> Subscriptions { get; } = [];

            public void SetAutoSwap(bool enabled)
            {
                AutomationSettings.Object.AutoSwapAramBench = enabled;
                AutomationSettings.Raise(settings => settings.PropertyChanged += null,
                    new PropertyChangedEventArgs(nameof(IGameAutomationSettings.AutoSwapAramBench)));
            }

            public void Publish(string uri, object data)
            {
                Subscriptions[uri](new OnWebsocketEventArgs
                {
                    Data = data,
                    EventType = "Update",
                    Uri = uri
                });
            }

            public TaskCompletionSource<int> SwapRequested { get; } = new(
                TaskCreationOptions.RunContinuationsAsynchronously);

            public MatchService Service { get; set; }

            public bool HttpInitialized { get; set; }
        }
    }
}
