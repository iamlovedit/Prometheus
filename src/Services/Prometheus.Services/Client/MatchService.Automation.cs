using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using Prometheus.Core.Logging;
using Prometheus.Core.Models;
using Prometheus.Services.Interfaces;
using Prometheus.Services.Interfaces.Client;
using Serilog;
using Serilog.Events;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Text;

namespace Prometheus.Services.Client
{
    /// <summary>
    /// Coordinates ready-check, reconnect, ARAM bench and champion-select automation.
    /// </summary>
    public partial class MatchService
    {
        private void TriggerAutomation(PhaseContext context, bool championSelectUpdated = false)
        {
            if (!IsCurrentPhase(context))
            {
                return;
            }

            if (context.Phase == GameflowPhase.ReadyCheck &&
                AutomationSettings.AutoAcceptReadyCheck)
            {
                StartAutoAccept(context);
            }

            if (context.Phase == GameflowPhase.Reconnect && AutomationSettings.AutoReconnect)
            {
                if (CanAutoReconnect(context))
                {
                    StartAutoReconnect(context);
                }
                else
                {
                    CancelAutoReconnect();
                }
            }
            else
            {
                CancelAutoReconnect();
            }

            if (context.Phase == GameflowPhase.ChampSelect &&
                AutomationSettings.AutoSwapAramBench)
            {
                StartAutoAramBenchSwap(context, championSelectUpdated);
            }
            else
            {
                CancelAutoAramBenchSwap();
            }

            if (context.Phase == GameflowPhase.ChampSelect &&
                (AutomationSettings.AutoPickChampion ||
                 AutomationSettings.AutoBanChampion))
            {
                StartAutoChampionSelectAction(context);
            }
            else
            {
                CancelAutoChampionSelectAction(resetState: true);
            }
        }

        // A lobby update or a teammate changing another bench slot must not
        // interrupt a swap while the same target is still the best choice.
        private readonly record struct AramBenchSwapState(
            long PhaseInstance, int LocalChampionId, int TargetChampionId);

        private sealed class AramBenchSwapWork(AramBenchSwapState state, bool isRecovery)
        {
            public AramBenchSwapState State { get; } = state;
            public bool IsRecovery { get; } = isRecovery;
            public bool CanRecover { get; set; }
            public TaskCompletionSource Confirmed { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private static int GetLocalAramChampion(ChampionSelectSnapshot session)
        {
            return session?.MyTeam?.FirstOrDefault(member =>
                member?.CellId == session.LocalPlayerCellId)?.ChampionId ?? 0;
        }

        private AramBenchSwapState? GetAramBenchSwapState(
            PhaseContext context, LiveMatchSnapshot snapshot)
        {
            if (context.Phase != GameflowPhase.ChampSelect ||
                snapshot.ConnectionState != ConnectionState.Connected ||
                !AutomationSettings.AutoSwapAramBench)
            {
                return null;
            }

            var preferred = AutomationSettings.PreferredAramChampionIds;
            var session = snapshot.ChampionSelect;
            var current = GetLocalAramChampion(session);
            if (preferred is null || preferred.Count == 0 ||
                (current > 0 && preferred.Contains(current)))
            {
                return null;
            }

            var mode = GameModeResolver.Classify(snapshot);
            if (mode is not (GameModeKind.Aram or GameModeKind.HextechAram))
            {
                // A visible bench warrants rechecking missing queue data, but
                // never authorizes a swap until the mode has been confirmed.
                return mode == GameModeKind.Unknown && session?.BenchEnabled == true
                    ? new AramBenchSwapState(context.Instance, current, 0)
                    : null;
            }

            var target = 0;
            if (current > 0 && session.BenchEnabled)
            {
                var bench = (session.BenchChampions ?? [])
                    .Where(champion => champion?.ChampionId > 0)
                    .Select(champion => champion.ChampionId)
                    .ToHashSet();
                target = preferred.FirstOrDefault(bench.Contains);
            }

            // A zero target waits for the initial assignment or a bench update.
            return new AramBenchSwapState(context.Instance, current, target);
        }

        private void StartAutoAramBenchSwap(PhaseContext context, bool championSelectUpdated = false)
        {
            CancellationTokenSource previousCts;
            lock (_stateSync)
            {
                // Events may arrive before HTTP initialization. Leave the target
                // eligible for the connection's first successful refresh.
                if (!IsCurrentPhase(context) || !_leagueClient.Connected ||
                    !_httpService.IsInitialized)
                {
                    return;
                }

                var snapshot = GetCurrentSnapshot();
                var previous = _aramBenchSwap;
                if (previous is { State.TargetChampionId: > 0 } &&
                    previous.State.PhaseInstance == context.Instance &&
                    GetLocalAramChampion(snapshot.ChampionSelect) == previous.State.TargetChampionId)
                {
                    // The websocket update can precede the POST response. Let the
                    // write finish instead of cancelling it on its own result.
                    _aramBenchSwap = null;
                    previous.Confirmed.TrySetResult();
                    return;
                }

                // After the bounded retry window, a fresh champion-select event
                // can re-arm the unchanged target once. Never start a second writer.
                var state = GetAramBenchSwapState(context, snapshot);
                var recovery = previous?.State == state;
                if (recovery && (!championSelectUpdated || previous?.CanRecover != true))
                {
                    return;
                }

                previousCts = _aramBenchSwapAutomationCts;
                _aramBenchSwapAutomationCts = null;
                _aramBenchSwap = null;

                if (state is { } active)
                {
                    _aramBenchSwap = new AramBenchSwapWork(active, recovery);
                    _aramBenchSwapAutomationCts =
                        CancellationTokenSource.CreateLinkedTokenSource(context.Token);
                    var token = _aramBenchSwapAutomationCts.Token;
                    _aramBenchSwapAutomationTask = active.TargetChampionId > 0
                        ? RunAramBenchSwapAsync(context, _aramBenchSwap, token)
                        : RefreshAramBenchUntilReadyAsync(context, token);
                }
            }

            previousCts?.Cancel();
            previousCts?.Dispose();
        }

        private async Task RefreshAramBenchUntilReadyAsync(
            PhaseContext context,
            CancellationToken cancellationToken)
        {
            foreach (var delay in AramBenchReadinessRefreshDelays)
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                await RefreshAramBenchAsync(context, cancellationToken).ConfigureAwait(false);
            }
        }

        private async Task<bool> RefreshAramBenchAsync(
            PhaseContext context, CancellationToken cancellationToken)
        {
            if (!IsCurrentPhase(context) || !AutomationSettings.AutoSwapAramBench ||
                !_leagueClient.Connected || !_httpService.IsInitialized)
            {
                return false;
            }

            var previous = GetCurrentSnapshot();
            GameflowSessionSnapshot gameflow = null;
            ChampionSelectSnapshot bench = null;
            try
            {
                if (GameModeResolver.Classify(previous) == GameModeKind.Unknown)
                {
                    gameflow = await _gameService.GetGameflowSessionSnapshotAsync(
                        cancellationToken).ConfigureAwait(false);
                    if (ParsePhase(gameflow?.Phase) != GameflowPhase.ChampSelect)
                    {
                        return false;
                    }
                }
                else
                {
                    bench = await _gameService.GetChampionSelectSnapshotAsync(
                        cancellationToken).ConfigureAwait(false);
                    if (bench is null)
                    {
                        return false;
                    }

                    NormalizeChampionSelect(bench);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                _logger.Debug(
                    "Unable to refresh the ARAM bench. ErrorType={ErrorType}",
                    exception.GetType().Name);
                return false;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!IsCurrentPhase(context))
            {
                return false;
            }

            PublishResourceUpdate(snapshot =>
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return null;
                }

                if (gameflow is not null &&
                    ReferenceEquals(snapshot.GameflowSession, previous.GameflowSession))
                {
                    snapshot.GameflowSession = gameflow;
                    return snapshot;
                }

                if (bench is not null &&
                    ReferenceEquals(snapshot.ChampionSelect, previous.ChampionSelect))
                {
                    snapshot.ChampionSelect = bench;
                    return snapshot;
                }

                return null;
            });

            StartAutoAramBenchSwap(context);
            ScheduleRosterRefresh();
            return true;
        }

        private async Task RunAramBenchSwapAsync(
            PhaseContext context,
            AramBenchSwapWork work,
            CancellationToken cancellationToken)
        {
            var championId = work.State.TargetChampionId;
            var confirmed = work.Confirmed.Task;
            var operationId = Guid.NewGuid();
            var stopwatch = Stopwatch.StartNew();
            var attemptCount = 0;
            var accepted = false;
            Exception lastError = null;

            try
            {
                var limit = work.IsRecovery ? 1 : AramBenchSwapRetryDelays.Length;
                for (var index = 0; index <= limit; index++)
                {
                    // A 2xx only acknowledges the request. Wait for the local
                    // champion to change, then read the bench before any retry.
                    var checkOnly = index == limit;
                    var delay = checkOnly
                        ? TimeSpan.FromMilliseconds(500)
                        : AramBenchSwapRetryDelays[index];
                    if (delay > TimeSpan.Zero)
                    {
                        await Task.WhenAny(confirmed, Task.Delay(delay, cancellationToken))
                            .ConfigureAwait(false);
                        cancellationToken.ThrowIfCancellationRequested();
                        if (confirmed.IsCompleted)
                        {
                            break;
                        }

                        if (!await RefreshAramBenchAsync(context, cancellationToken)
                                .ConfigureAwait(false))
                        {
                            continue;
                        }
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    if (checkOnly || confirmed.IsCompleted || !IsCurrentPhase(context) ||
                        GetAramBenchSwapState(context, GetCurrentSnapshot()) != work.State)
                    {
                        break;
                    }

                    if (!_leagueClient.Connected || !_httpService.IsInitialized)
                    {
                        LogAramBenchSwapResult(
                            LogEventLevel.Warning,
                            "Rejected",
                            operationId,
                            context,
                            championId,
                            attemptCount,
                            stopwatch.ElapsedMilliseconds,
                            "Automatic ARAM champion swap was rejected because LCU is unavailable.");
                        return;
                    }

                    attemptCount++;
                    try
                    {
                        await _gameService.SwapAramBenchChampionAsync(
                            championId, cancellationToken).ConfigureAwait(false);
                        accepted = true;
                        lastError = null;
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        lastError = exception;
                        _logger.Debug(
                            "ARAM bench swap {OperationId} attempt {AttemptCount} failed for champion {ChampionId}. ErrorType={ErrorType}",
                            operationId, attemptCount, championId, exception.GetType().Name);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The outcome below also handles confirmation racing with cancellation.
            }

            if (accepted && confirmed.IsCompletedSuccessfully)
            {
                LogAramBenchSwapResult(
                    LogEventLevel.Information, "Succeeded", operationId, context,
                    championId, attemptCount, stopwatch.ElapsedMilliseconds,
                    "Automatic ARAM champion swap was confirmed.");
            }
            else if (cancellationToken.IsCancellationRequested || !IsCurrentPhase(context) ||
                     GetAramBenchSwapState(context, GetCurrentSnapshot()) != work.State)
            {
                LogAramBenchSwapResult(
                    LogEventLevel.Information, "Cancelled", operationId, context,
                    championId, attemptCount, stopwatch.ElapsedMilliseconds,
                    "Automatic ARAM champion swap was cancelled.");
            }
            else
            {
                lock (_stateSync)
                {
                    work.CanRecover = !work.IsRecovery;
                }

                LogAramBenchSwapResult(
                    LogEventLevel.Error, "Failed", operationId, context,
                    championId, attemptCount, stopwatch.ElapsedMilliseconds,
                    lastError is null
                        ? "LCU did not confirm the requested ARAM champion."
                        : "Automatic ARAM champion swap failed.",
                    lastError);
            }
        }

        private void CancelAutoAramBenchSwap()
        {
            CancellationTokenSource cancellationTokenSource;
            lock (_stateSync)
            {
                cancellationTokenSource = _aramBenchSwapAutomationCts;
                _aramBenchSwapAutomationCts = null;
                _aramBenchSwap = null;
            }

            cancellationTokenSource?.Cancel();
            cancellationTokenSource?.Dispose();
        }

        private static void LogAramBenchSwapResult(
            LogEventLevel level,
            string outcome,
            Guid operationId,
            PhaseContext context,
            int championId,
            int attemptCount,
            long durationMs,
            string displayMessage,
            Exception exception = null)
        {
            var properties = new Dictionary<string, object>
            {
                ["ChampionId"] = championId,
                ["TargetType"] = "Champion",
                ["TargetId"] = championId,
                ["GameflowPhase"] = context.RawPhase,
                ["PhaseInstance"] = context.Instance,
                ["AttemptCount"] = attemptCount,
                ["DurationMs"] = durationMs
            };
            if (exception is HttpRequestException httpException &&
                httpException.StatusCode.HasValue)
            {
                properties["HttpStatusCode"] = (int)httpException.StatusCode.Value;
            }

            if (exception is not null)
            {
                properties["ErrorType"] = exception.GetType().Name;
            }

            OperationLog.Write(
                level,
                "champ_select.bench.swap",
                "ChampionSelect",
                "Automation",
                outcome,
                operationId,
                "MatchService",
                displayMessage,
                properties);
        }

        private void StartAutoChampionSelectAction(PhaseContext context)
        {
            var championSelect = GetCurrentSnapshot().ChampionSelect;
            var action = FindActiveLocalChampionSelectAction(championSelect);
            if (action is null)
            {
                CancelAutoChampionSelectAction(resetState: true);
                return;
            }

            var isPick = string.Equals(
                action.Type, "pick", StringComparison.OrdinalIgnoreCase);
            var enabled = isPick
                ? AutomationSettings.AutoPickChampion
                : AutomationSettings.AutoBanChampion;
            if (!enabled)
            {
                CancelAutoChampionSelectAction(resetState: true);
                return;
            }

            var preferredChampionIds = (isPick
                    ? AutomationSettings.PreferredPickChampionIds
                    : AutomationSettings.PreferredBanChampionIds)?
                .Where(championId => championId > 0)
                .Distinct()
                .ToArray() ?? [];
            var stateSignature = BuildChampionSelectAutomationState(
                context, championSelect, action, preferredChampionIds);

            CancellationTokenSource previousCts;
            lock (_stateSync)
            {
                if (!_started || context.Version != _phaseVersion ||
                    context.Token.IsCancellationRequested ||
                    string.Equals(
                        _lastChampionSelectAutomationState,
                        stateSignature,
                        StringComparison.Ordinal))
                {
                    return;
                }

                previousCts = _championSelectAutomationCts;
                _championSelectAutomationCts = null;
                _lastChampionSelectAutomationState = stateSignature;

                if (preferredChampionIds.Length > 0)
                {
                    _championSelectAutomationCts =
                        CancellationTokenSource.CreateLinkedTokenSource(context.Token);
                    var token = _championSelectAutomationCts.Token;
                    _championSelectAutomationTask = RunAutoChampionSelectActionAsync(
                        context,
                        action,
                        preferredChampionIds,
                        token);
                }
            }

            previousCts?.Cancel();
            previousCts?.Dispose();
        }

        private async Task RunAutoChampionSelectActionAsync(
            PhaseContext context,
            ChampionSelectActionSnapshot action,
            IReadOnlyList<int> preferredChampionIds,
            CancellationToken cancellationToken)
        {
            var operationId = Guid.NewGuid();
            var stopwatch = Stopwatch.StartNew();
            var attemptCount = 0;
            var isPick = string.Equals(
                action.Type, "pick", StringComparison.OrdinalIgnoreCase);
            Exception lastError = null;
            var lastChampionId = 0;

            try
            {
                if (!IsCurrentChampionSelectAction(context, action))
                {
                    return;
                }

                if (!_leagueClient.Connected || !_httpService.IsInitialized)
                {
                    LogChampionSelectAutomationResult(
                        LogEventLevel.Warning,
                        "Rejected",
                        operationId,
                        context,
                        action,
                        0,
                        attemptCount,
                        stopwatch.ElapsedMilliseconds,
                        "Automatic champion-select action was rejected because LCU is unavailable.");
                    return;
                }

                IReadOnlyList<int> availableChampionIds = isPick
                    ? await _gameService.GetPickableChampionIdsAsync(cancellationToken)
                        .ConfigureAwait(false)
                    : await _gameService.GetBannableChampionIdsAsync(cancellationToken)
                        .ConfigureAwait(false);
                var candidates = FindChampionSelectCandidates(
                    GetCurrentSnapshot().ChampionSelect,
                    action,
                    preferredChampionIds,
                    availableChampionIds)
                    .Take(ChampionSelectActionRetryDelays.Length)
                    .ToArray();
                if (candidates.Length == 0)
                {
                    LogChampionSelectAutomationResult(
                        LogEventLevel.Warning,
                        "Skipped",
                        operationId,
                        context,
                        action,
                        0,
                        attemptCount,
                        stopwatch.ElapsedMilliseconds,
                        isPick
                            ? "Automatic champion picking was skipped because no preferred champion is available."
                            : "Automatic champion banning was skipped because no preferred champion is available.");
                    return;
                }

                for (var candidateIndex = 0;
                     candidateIndex < candidates.Length;
                     candidateIndex++)
                {
                    var delay = ChampionSelectActionRetryDelays[candidateIndex];
                    if (delay > TimeSpan.Zero)
                    {
                        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                    }

                    if (!IsCurrentChampionSelectAction(context, action))
                    {
                        LogChampionSelectAutomationResult(
                            LogEventLevel.Information,
                            "Cancelled",
                            operationId,
                            context,
                            action,
                            lastChampionId,
                            attemptCount,
                            stopwatch.ElapsedMilliseconds,
                            "Automatic champion-select action was cancelled because the active turn changed.");
                        return;
                    }

                    lastChampionId = candidates[candidateIndex];
                    attemptCount++;
                    try
                    {
                        await _gameService.CompleteChampionSelectActionAsync(
                                action, lastChampionId, cancellationToken)
                            .ConfigureAwait(false);
                        LogChampionSelectAutomationResult(
                            LogEventLevel.Information,
                            "Succeeded",
                            operationId,
                            context,
                            action,
                            lastChampionId,
                            attemptCount,
                            stopwatch.ElapsedMilliseconds,
                            isPick
                                ? "Automatic champion pick request was accepted."
                                : "Automatic champion ban request was accepted.");
                        return;
                    }
                    catch (OperationCanceledException) when (
                        cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        lastError = exception;
                        Log.Debug(
                            exception,
                            "Automatic champion-select attempt {AttemptCount} failed for action {ActionId} and champion {ChampionId}",
                            attemptCount,
                            action.Id,
                            lastChampionId);
                    }
                }

                if (lastError is not null &&
                    IsCurrentChampionSelectAction(context, action))
                {
                    LogChampionSelectAutomationResult(
                        LogEventLevel.Error,
                        "Failed",
                        operationId,
                        context,
                        action,
                        lastChampionId,
                        attemptCount,
                        stopwatch.ElapsedMilliseconds,
                        isPick
                            ? "Automatic champion picking failed."
                            : "Automatic champion banning failed.",
                        lastError);
                }
            }
            catch (OperationCanceledException) when (
                cancellationToken.IsCancellationRequested)
            {
                LogChampionSelectAutomationResult(
                    LogEventLevel.Information,
                    "Cancelled",
                    operationId,
                    context,
                    action,
                    lastChampionId,
                    attemptCount,
                    stopwatch.ElapsedMilliseconds,
                    "Automatic champion-select action was cancelled.");
            }
            catch (Exception exception)
            {
                LogChampionSelectAutomationResult(
                    LogEventLevel.Error,
                    "Failed",
                    operationId,
                    context,
                    action,
                    lastChampionId,
                    attemptCount,
                    stopwatch.ElapsedMilliseconds,
                    isPick
                        ? "Automatic champion picking failed."
                        : "Automatic champion banning failed.",
                    exception);
            }
        }

        private bool IsCurrentChampionSelectAction(
            PhaseContext context,
            ChampionSelectActionSnapshot expectedAction)
        {
            if (!IsCurrentPhase(context) ||
                context.Phase != GameflowPhase.ChampSelect)
            {
                return false;
            }

            var currentAction = FindActiveLocalChampionSelectAction(
                GetCurrentSnapshot().ChampionSelect);
            if (currentAction is null ||
                currentAction.Id != expectedAction.Id ||
                !string.Equals(
                    currentAction.Type,
                    expectedAction.Type,
                    StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return string.Equals(
                currentAction.Type, "pick", StringComparison.OrdinalIgnoreCase)
                ? AutomationSettings.AutoPickChampion
                : AutomationSettings.AutoBanChampion;
        }

        private static ChampionSelectActionSnapshot FindActiveLocalChampionSelectAction(
            ChampionSelectSnapshot championSelect)
        {
            if (championSelect is null)
            {
                return null;
            }

            return championSelect.Actions?
                .Where(round => round is not null)
                .SelectMany(round => round)
                .FirstOrDefault(action =>
                    action is not null &&
                    action.ActorCellId == championSelect.LocalPlayerCellId &&
                    action.IsInProgress &&
                    !action.Completed &&
                    (string.Equals(
                         action.Type, "pick", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(
                         action.Type, "ban", StringComparison.OrdinalIgnoreCase)));
        }

        private static IEnumerable<int> FindChampionSelectCandidates(
            ChampionSelectSnapshot championSelect,
            ChampionSelectActionSnapshot action,
            IReadOnlyList<int> preferredChampionIds,
            IReadOnlyList<int> availableChampionIds)
        {
            var available = availableChampionIds?
                .Where(championId => championId > 0)
                .ToHashSet() ?? [];
            if (available.Count == 0)
            {
                return [];
            }

            var unavailable = new HashSet<int>();
            foreach (var championId in championSelect?.Bans?.MyTeamBans ?? [])
            {
                unavailable.Add(championId);
            }
            foreach (var championId in championSelect?.Bans?.TheirTeamBans ?? [])
            {
                unavailable.Add(championId);
            }

            if (string.Equals(action.Type, "ban", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var member in championSelect?.MyTeam ?? [])
                {
                    if (member?.ChampionPickIntent > 0)
                    {
                        unavailable.Add(member.ChampionPickIntent);
                    }
                }
            }

            return preferredChampionIds?
                .Where(championId =>
                    championId > 0 &&
                    available.Contains(championId) &&
                    !unavailable.Contains(championId))
                .Distinct() ?? [];
        }

        private static string BuildChampionSelectAutomationState(
            PhaseContext context,
            ChampionSelectSnapshot championSelect,
            ChampionSelectActionSnapshot action,
            IReadOnlyList<int> preferredChampionIds)
        {
            var builder = new StringBuilder()
                .Append(context.Instance).Append('|')
                .Append(action.Id).Append('|')
                .Append(action.Type).Append('|')
                .Append(action.ChampionId).Append('|')
                .Append(action.IsInProgress).Append('|')
                .Append(action.Completed).Append('|');

            foreach (var member in championSelect?.MyTeam ?? [])
            {
                builder.Append(member?.CellId ?? 0).Append(':')
                    .Append(member?.ChampionId ?? 0).Append(':')
                    .Append(member?.ChampionPickIntent ?? 0).Append(',');
            }

            builder.Append('|');
            foreach (var championId in championSelect?.Bans?.MyTeamBans ?? [])
            {
                builder.Append(championId).Append(',');
            }
            foreach (var championId in championSelect?.Bans?.TheirTeamBans ?? [])
            {
                builder.Append(championId).Append(',');
            }

            builder.Append('|');
            foreach (var championId in preferredChampionIds ?? [])
            {
                builder.Append(championId).Append(',');
            }

            return builder.ToString();
        }

        private void CancelAutoChampionSelectAction(bool resetState)
        {
            CancellationTokenSource cancellationTokenSource;
            lock (_stateSync)
            {
                cancellationTokenSource = _championSelectAutomationCts;
                _championSelectAutomationCts = null;
                if (resetState)
                {
                    _lastChampionSelectAutomationState = string.Empty;
                }
            }

            cancellationTokenSource?.Cancel();
            cancellationTokenSource?.Dispose();
        }

        private static void LogChampionSelectAutomationResult(
            LogEventLevel level,
            string outcome,
            Guid operationId,
            PhaseContext context,
            ChampionSelectActionSnapshot action,
            int championId,
            int attemptCount,
            long durationMs,
            string displayMessage,
            Exception exception = null)
        {
            var isPick = string.Equals(
                action.Type, "pick", StringComparison.OrdinalIgnoreCase);
            var properties = new Dictionary<string, object>
            {
                ["ActionId"] = action.Id,
                ["ChampionId"] = championId,
                ["TargetType"] = "Champion",
                ["TargetId"] = championId,
                ["GameflowPhase"] = context.RawPhase,
                ["PhaseInstance"] = context.Instance,
                ["AttemptCount"] = attemptCount,
                ["DurationMs"] = durationMs
            };
            if (exception is HttpRequestException httpException &&
                httpException.StatusCode.HasValue)
            {
                properties["HttpStatusCode"] = (int)httpException.StatusCode.Value;
            }
            if (exception is not null)
            {
                properties["ErrorType"] = exception.GetType().Name;
            }

            OperationLog.Write(
                level,
                isPick ? "champ_select.pick" : "champ_select.ban",
                "ChampionSelect",
                "Automation",
                outcome,
                operationId,
                "MatchService",
                displayMessage,
                properties,
                exception);
        }

        private void StartAutoAccept(PhaseContext context)
        {
            CancellationToken token;
            lock (_stateSync)
            {
                if (!_started || _lastAutoAcceptInstance == context.Instance ||
                    !AutomationSettings.AutoAcceptReadyCheck)
                {
                    return;
                }

                _lastAutoAcceptInstance = context.Instance;
                _acceptAutomationCts?.Cancel();
                _acceptAutomationCts?.Dispose();
                _acceptAutomationCts = CancellationTokenSource.CreateLinkedTokenSource(context.Token);
                token = _acceptAutomationCts.Token;
                _acceptAutomationTask = RunAutomationAsync(
                    "Automatic ready-check acceptance", context,
                    AcceptRetryDelays, _gameService.AcceptMatchAsync, token);
            }
        }

        private void StartAutoReconnect(PhaseContext context)
        {
            if (!CanAutoReconnect(context))
            {
                return;
            }

            CancellationToken token;
            lock (_stateSync)
            {
                if (!_started || context.Version != _phaseVersion ||
                    context.Token.IsCancellationRequested ||
                    _lastAutoReconnectInstance == context.Instance ||
                    !AutomationSettings.AutoReconnect)
                {
                    return;
                }

                _lastAutoReconnectInstance = context.Instance;
                _reconnectAutomationCts?.Cancel();
                _reconnectAutomationCts?.Dispose();
                _reconnectAutomationCts = CancellationTokenSource.CreateLinkedTokenSource(context.Token);
                token = _reconnectAutomationCts.Token;
                _reconnectAutomationTask = RunAutomationAsync(
                    "Automatic game reconnect", context,
                    ReconnectRetryDelays,
                    cancellationToken => ReconnectGameIfConfirmedAsync(
                        context, cancellationToken),
                    token,
                    () => CanAutoReconnect(context));
            }
        }

        private async Task ReconnectGameIfConfirmedAsync(
            PhaseContext context,
            CancellationToken cancellationToken)
        {
            if (!CanAutoReconnect(context) || !_leagueClient.Connected ||
                !_httpService.IsInitialized)
            {
                return;
            }

            var phaseTask = _gameService.GetGameflowPhaseAsync(cancellationToken);
            var sessionTask = _gameService.GetGameflowSessionSnapshotAsync(cancellationToken);
            await Task.WhenAll(phaseTask, sessionTask).ConfigureAwait(false);

            var rawPhase = await phaseTask.ConfigureAwait(false);
            var session = await sessionTask.ConfigureAwait(false);
            if (ParsePhase(rawPhase) != GameflowPhase.Reconnect ||
                ParsePhase(session?.Phase) != GameflowPhase.Reconnect ||
                session?.GameClient?.Running != true)
            {
                return;
            }

            if (!CanAutoReconnect(context) || !_leagueClient.Connected ||
                !_httpService.IsInitialized)
            {
                return;
            }

            await _gameService.ReconnectGameAsync(cancellationToken).ConfigureAwait(false);
        }

        private bool CanAutoReconnect(PhaseContext context)
        {
            var snapshot = GetCurrentSnapshot();
            return context.Phase == GameflowPhase.Reconnect &&
                   snapshot.GameflowPhase == GameflowPhase.Reconnect &&
                   ParsePhase(snapshot.GameflowSession?.Phase) == GameflowPhase.Reconnect &&
                   snapshot.GameflowSession?.GameClient?.Running == true;
        }

        private void CancelAutoReconnect()
        {
            CancellationTokenSource cancellationTokenSource;
            lock (_stateSync)
            {
                cancellationTokenSource = _reconnectAutomationCts;
            }

            cancellationTokenSource?.Cancel();
        }

        private async Task RunAutomationAsync(string operationName, PhaseContext context,
            IReadOnlyList<TimeSpan> retryDelays, Func<CancellationToken, Task> operation,
            CancellationToken cancellationToken, Func<bool> canExecute = null)
        {
            Exception lastError = null;
            for (var attempt = 0; attempt < retryDelays.Count; attempt++)
            {
                if (retryDelays[attempt] > TimeSpan.Zero)
                {
                    await Task.Delay(retryDelays[attempt], cancellationToken).ConfigureAwait(false);
                }

                if (!IsCurrentPhase(context) || canExecute?.Invoke() == false)
                {
                    return;
                }

                try
                {
                    await operation(cancellationToken).ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    lastError = exception;
                }
            }

            if (lastError is not null && IsCurrentPhase(context))
            {
                PublishError($"{operationName} failed after {retryDelays.Count} attempts.",
                    lastError, false);
            }
        }

        private void HandleAutomationSettingsChanged(object sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName is nameof(IGameAutomationSettings.AutoAcceptReadyCheck)
                or nameof(IGameAutomationSettings.AutoAccept)
                or nameof(IGameAutomationSettings.IsAutoAcceptEnabled))
            {
                if (!AutomationSettings.AutoAcceptReadyCheck)
                {
                    _acceptAutomationCts?.Cancel();
                }
                else
                {
                    TriggerAutomation(GetCurrentPhaseContext());
                }
            }

            if (args.PropertyName is nameof(IGameAutomationSettings.AutoReconnect)
                or nameof(IGameAutomationSettings.IsAutoReconnectEnabled))
            {
                if (!AutomationSettings.AutoReconnect)
                {
                    _reconnectAutomationCts?.Cancel();
                }
                else
                {
                    TriggerAutomation(GetCurrentPhaseContext());
                }
            }

            if (args.PropertyName is nameof(IGameAutomationSettings.AutoSwapAramBench)
                or nameof(IGameAutomationSettings.PreferredAramChampionIds))
            {
                CancelAutoAramBenchSwap();
                if (AutomationSettings.AutoSwapAramBench)
                {
                    TriggerAutomation(GetCurrentPhaseContext());
                }
            }


            if (args.PropertyName is nameof(IGameAutomationSettings.AutoPickChampion)
                or nameof(IGameAutomationSettings.AutoBanChampion)
                or nameof(IGameAutomationSettings.PreferredPickChampionIds)
                or nameof(IGameAutomationSettings.PreferredBanChampionIds))
            {
                CancelAutoChampionSelectAction(resetState: true);
                if (AutomationSettings.AutoPickChampion ||
                    AutomationSettings.AutoBanChampion)
                {
                    TriggerAutomation(GetCurrentPhaseContext());
                }
            }
        }

    }
}
