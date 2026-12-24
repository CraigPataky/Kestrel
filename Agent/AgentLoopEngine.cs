using System.Text.Json;
using Kestrel.Chrono;
using Kestrel.Config;
using Kestrel.Memory;
using Kestrel.Telemetry;
using Kestrel.Tools;
using Microsoft.Extensions.AI;

namespace Kestrel.Agent;

/// <summary>
/// Deterministic, single-threaded, synchronous gear-train agent engine.
/// On each wake cycle, the worker thread runs: Wake -> Think -> 1 Synchronous Tool -> Observe -> Repeat,
/// until the agent explicitly schedules its own sleep via EnterSleep or hits the safety step cap.
/// </summary>
public sealed class AgentLoopEngine : IDisposable
{
    private const string CoreProtocolPrompt =
        "CORE HARNESS PROTOCOL (NON-OVERRIDABLE):\n" +
        "- You are an autonomous embodied harness agent—NOT a conversational chatbot.\n" +
        "- You operate strictly synchronously and MUST invoke exactly one registered tool on every turn.\n" +
        "- NEVER respond with plain-text chat or un-tooled prose; all observations and communication MUST go exclusively through an explicit tool (such as Comment).\n" +
        "- When your work for this wake cycle is finished, call EnterSleep with your chosen duration in minutes and your next wake objective.";

    private const string DefaultBootObjective =
        "Wake up, orient yourself from state/journal/files, and carry out your job description.";

    private readonly LoadedConfig _config;
    private readonly AgentMemoryModule _memory;
    private readonly AgentIdentityModule _identity;
    private readonly SleepController _chrono;
    private readonly AgentTools _tools;
    private readonly PlannerClientFactory _plannerFactory;
    private readonly WakeTokenTracker _tokens;
    private readonly ITelemetryBus _bus;
    private readonly object _gate = new();
    private readonly Dictionary<string, ToolContextStats> _contextByTool = new(StringComparer.OrdinalIgnoreCase);

    private IChatClient? _plannerClient;
    private CancellationTokenSource? _cts;
    private Thread? _worker;
    private string? _cycleId;
    private bool _keepGoing;

    public bool IsRunning { get; private set; }

    public AgentLoopEngine(
        LoadedConfig config,
        AgentMemoryModule memory,
        AgentIdentityModule identity,
        SleepController chrono,
        AgentTools tools,
        PlannerClientFactory plannerFactory,
        WakeTokenTracker tokens,
        ITelemetryBus bus)
    {
        _config = config;
        _memory = memory;
        _identity = identity;
        _chrono = chrono;
        _tools = tools;
        _plannerFactory = plannerFactory;
        _tokens = tokens;
        _bus = bus;
    }

    public void Initialize()
    {
        lock (_gate)
        {
            _plannerClient ??= _plannerFactory.GetClient();
        }

        if (_config.Options.Chrono.AutoResumeOnBoot)
        {
            var savedObjective = _memory.TryGetStateString("wake_objective");
            var objective = string.IsNullOrWhiteSpace(savedObjective)
                ? DefaultBootObjective
                : savedObjective;

            Start(objective);
        }
    }

    public string Start(string objective, int maxSteps = 40)
    {
        lock (_gate)
        {
            if (IsRunning) return "LOOP_ALREADY_RUNNING";

            _plannerClient ??= _plannerFactory.GetClient();
            if (_plannerClient is null)
            {
                _bus.Emit("AGENT_LOOP_STATE", new
                {
                    mode = "STOPPED",
                    reason = "LLM_UNAVAILABLE",
                    detail = $"Planner client is not available. Check {_config.LlmCredentialsPath}."
                });
                return "LOOP_NOT_STARTED: LLM_UNAVAILABLE";
            }

            var cleanObjective = string.IsNullOrWhiteSpace(objective)
                ? DefaultBootObjective
                : objective.Trim();

            var clampedSteps = Math.Clamp(maxSteps, 1, 200);
            _cycleId = Guid.NewGuid().ToString("N")[..8];
            _cts = new CancellationTokenSource();
            _keepGoing = true;
            _contextByTool.Clear();
            IsRunning = true;

            var cycleId = _cycleId;
            var token = _cts.Token;

            _worker = new Thread(() => RunLoop(cycleId, cleanObjective, clampedSteps, token))
            {
                IsBackground = true,
                Name = "Kestrel.AgentLoop"
            };
            _worker.Start();

            _bus.Emit("AGENT_LOOP_STATE", new
            {
                mode = "RUNNING",
                cycle = cycleId,
                objective = cleanObjective,
                maxSteps = clampedSteps
            });

            return $"LOOP_STARTED: cycle={cycleId}";
        }
    }

    public string Stop(string reason = "OPERATOR_STOP")
    {
        Thread? workerToJoin;

        lock (_gate)
        {
            if (!IsRunning || _cts is null) return "LOOP_NOT_RUNNING";
            _keepGoing = false;
            _cts.Cancel();
            _chrono.TriggerEarlyWake(reason);
            workerToJoin = _worker;
            _bus.Emit("AGENT_LOOP_STATE", new { mode = "STOPPING", cycle = _cycleId, reason });
        }

        if (workerToJoin is not null && Thread.CurrentThread != workerToJoin)
        {
            workerToJoin.Join(TimeSpan.FromSeconds(2));
        }

        return "LOOP_STOP_REQUESTED";
    }

    private void RunLoop(string cycleId, string initialObjective, int maxSteps, CancellationToken token)
    {
        string? lastResult = null;
        var stopReason = "STOP_REQUESTED";
        var currentObjective = initialObjective;
        var wakeReason = "BOOT_OR_START";
        var episode = 0;

        try
        {
            while (_keepGoing && !token.IsCancellationRequested)
            {
                episode++;
                var wakeSnapshot = CaptureWakeSnapshot(wakeReason);

                _bus.Emit("AGENT_LOOP_STATE", new
                {
                    mode = "WAKE",
                    cycle = cycleId,
                    episode,
                    objective = currentObjective,
                    wakeObjective = wakeSnapshot.WakeObjective,
                    wakeReason
                });

                _bus.Emit("AGENT_LOOP_STATE", new
                {
                    mode = "AWAKE",
                    cycle = cycleId,
                    episode,
                    objective = currentObjective
                });

                var episodeResult = RunAwakeEpisode(cycleId, episode, currentObjective, wakeSnapshot, maxSteps, token);
                var episodeTokens = _tokens.GetSnapshot();
                lastResult = episodeResult.LastResult;
                stopReason = episodeResult.Reason;
                PersistEpisodeSummary(episode, currentObjective, episodeResult, episodeTokens);

                if (!_keepGoing || token.IsCancellationRequested || episodeResult.FatalLlmError)
                {
                    if (token.IsCancellationRequested) stopReason = "CANCELLED";
                    break;
                }

                var sleepDuration = episodeResult.RequestedSleepMinutes ?? _chrono.MinSleepMinutes;
                var nextObjective = string.IsNullOrWhiteSpace(episodeResult.NextObjective)
                    ? "Continue autonomous observation and maintenance."
                    : episodeResult.NextObjective;

                _tokens.ResetForSleep("SLEEP");

                _bus.Emit("AGENT_LOOP_STATE", new
                {
                    mode = "SLEEP",
                    cycle = cycleId,
                    episode,
                    durationMinutes = sleepDuration,
                    nextObjective
                });

                var sleepOutcome = _chrono.Sleep(sleepDuration, nextObjective, token);
                if (sleepOutcome.StopRequested || !_keepGoing || token.IsCancellationRequested)
                {
                    stopReason = "CANCELLED";
                    break;
                }

                currentObjective = sleepOutcome.NextObjective;
                wakeReason = sleepOutcome.WakeReason;
            }
        }
        catch (Exception ex)
        {
            stopReason = "LOOP_FAULT";
            _bus.Emit("AGENT_LOOP_STATE", new
            {
                mode = "FAULTED",
                cycle = cycleId,
                error = ex.Message
            });
        }
        finally
        {
            _tokens.ResetForSleep("STOPPED");

            lock (_gate)
            {
                IsRunning = false;
                _worker = null;
                _cts?.Dispose();
                _cts = null;
            }

            _bus.Emit("AGENT_LOOP_STATE", new
            {
                mode = "STOPPED",
                cycle = cycleId,
                reason = stopReason,
                episode,
                last = Clip(lastResult)
            });
        }
    }

    private AwakeEpisodeResult RunAwakeEpisode(
        string cycleId,
        int episode,
        string objective,
        WakeSnapshot wake,
        int maxSteps,
        CancellationToken token)
    {
        if (_plannerClient is null)
            return new AwakeEpisodeResult(null, "LLM_UNAVAILABLE", objective, null, FatalLlmError: true);

        _tools.ResetSleepRequest();
        _tokens.ResetForWake(episode);

        var chatOptions = new ChatOptions
        {
            AllowMultipleToolCalls = false,
            ToolMode = ChatToolMode.RequireAny,
            Tools = [.. _tools.All]
        };

        var messages = BuildInitialConversation(objective, wake);
        string? lastResult = null;
        string endReason = "STEP_LIMIT_SLEEP";
        string nextObjective = objective;
        int sameResultCount = 0;
        int noToolTurnCount = 0;

        int configuredWrapUpSteps = Math.Clamp(_config.Options.Llm.WrapUpSteps, 1, 20);
        bool softWarningSent = false;
        bool napLockActive = false;
        int wrapUpTurnsRemaining = configuredWrapUpSteps;
        string napLockReason = string.Empty;
        int effectiveStepLimit = maxSteps;

        for (int step = 1; step <= effectiveStepLimit; step++)
        {
            if (token.IsCancellationRequested || !_keepGoing)
            {
                return new AwakeEpisodeResult(lastResult, "CANCELLED", nextObjective, null, FatalLlmError: false);
            }

            _bus.Emit("AGENT_LOOP_STEP", new
            {
                cycle = cycleId,
                episode,
                step,
                maxSteps = effectiveStepLimit,
                napLock = napLockActive,
                wrapUpTurnsRemaining = napLockActive ? wrapUpTurnsRemaining : (int?)null,
                objective,
                last = Clip(lastResult)
            });

            TrimHistoryIfNeeded(messages, _config.Options.Llm.MaxContextMessages);

            ChatResponse response;
            var plannerCall = ToolTrace.Call(_bus, "AgentLoop.Planner", new { episode, step, messageCount = messages.Count, napLock = napLockActive });
            try
            {
                response = _plannerClient.GetResponseAsync(messages, chatOptions, token).GetAwaiter().GetResult();
                var tokenSnap = _tokens.Record("AgentLoop.Planner", response.Usage, isMainContext: true, step: step);
                ToolTrace.Result(_bus, "AgentLoop.Planner", plannerCall, new
                {
                    text = Clip(response.Text),
                    messageCount = response.Messages.Count,
                    contextInputTokens = tokenSnap.LastContextInputTokens,
                    wakeTotalTokens = tokenSnap.WakeTotalTokens
                });
            }
            catch (OperationCanceledException)
            {
                return new AwakeEpisodeResult(lastResult, "CANCELLED", nextObjective, null, FatalLlmError: false);
            }
            catch (Exception ex)
            {
                ToolTrace.Error(_bus, "AgentLoop.Planner", plannerCall, ex);
                _bus.Emit("AGENT_PLANNER_STATUS", new { mode = "FAILED", reason = ex.Message });
                return new AwakeEpisodeResult(lastResult, "LLM_UNAVAILABLE", "Planner unavailable. Operator intervention required.", null, FatalLlmError: true);
            }

            if (!string.IsNullOrWhiteSpace(response.Text))
            {
                _bus.Emit("AGENT_PLANNER_RAW", new { episode, step, text = Clip(response.Text, 600) });
            }

            foreach (var assistantMsg in response.Messages)
            {
                messages.Add(assistantMsg);
            }

            var toolCalls = response.Messages
                .SelectMany(m => m.Contents)
                .OfType<FunctionCallContent>()
                .ToList();

            if (toolCalls.Count == 0)
            {
                if (TryParseFallbackTextToolCall(response.Text, out var fallbackTool, out var fallbackArgs))
                {
                    var output = ExecuteTrackedSynchronousTool(fallbackTool, fallbackArgs, EstimateChars(messages), napLockActive, token);

                    var sleepReq = _tools.ConsumePendingSleepRequest();
                    if (sleepReq is not null)
                    {
                        messages.Add(new ChatMessage(ChatRole.User, $"Tool '{fallbackTool}' result:\n{output}"));
                        return new AwakeEpisodeResult(output, "AGENT_SLEEP", sleepReq.WakeObjective, sleepReq.DurationMinutes, FatalLlmError: false);
                    }

                    var budgetOutcome = ApplyTokenBudgetPolicy(
                        episode,
                        step,
                        maxSteps,
                        configuredWrapUpSteps,
                        chatOptions,
                        ref softWarningSent,
                        ref napLockActive,
                        ref wrapUpTurnsRemaining,
                        ref napLockReason,
                        ref effectiveStepLimit);

                    messages.Add(new ChatMessage(ChatRole.User, $"Tool '{fallbackTool}' result:\n{output}{budgetOutcome.Notice}"));

                    if (budgetOutcome.ForceSleepNow)
                    {
                        return new AwakeEpisodeResult(
                            output,
                            "TOKEN_LIMIT_SLEEP",
                            "Resume work cleanly after nap-time token limit.",
                            _chrono.MinSleepMinutes,
                            FatalLlmError: false);
                    }

                    (lastResult, sameResultCount) = UpdateProgress(output, lastResult, sameResultCount);
                    if (sameResultCount >= 3)
                    {
                        return new AwakeEpisodeResult(lastResult, "NO_PROGRESS", "Reassess objective after repeated identical results.", _chrono.MinSleepMinutes, FatalLlmError: false);
                    }

                    noToolTurnCount = 0;
                    continue;
                }

                noToolTurnCount++;
                _bus.Emit("AGENT_PLANNER_STATUS", new
                {
                    mode = "TOOL_REQUIRED_VIOLATION",
                    episode,
                    step,
                    attempt = noToolTurnCount,
                    text = Clip(response.Text)
                });

                var violationBudget = ApplyTokenBudgetPolicy(
                    episode,
                    step,
                    maxSteps,
                    configuredWrapUpSteps,
                    chatOptions,
                    ref softWarningSent,
                    ref napLockActive,
                    ref wrapUpTurnsRemaining,
                    ref napLockReason,
                    ref effectiveStepLimit);

                if (violationBudget.ForceSleepNow)
                {
                    return new AwakeEpisodeResult(
                        lastResult,
                        "TOKEN_LIMIT_SLEEP",
                        "Resume work cleanly after nap-time token limit.",
                        _chrono.MinSleepMinutes,
                        FatalLlmError: false);
                }

                if (noToolTurnCount >= 3)
                {
                    return new AwakeEpisodeResult(
                        lastResult,
                        "NO_TOOL_PROGRESS",
                        "Resume monitoring and execute tools strictly (no plain-text replies).",
                        _chrono.MinSleepMinutes,
                        FatalLlmError: false);
                }

                messages.Add(new ChatMessage(
                    ChatRole.User,
                    $"PROTOCOL_ERROR: Plain-text responses are forbidden. You are a tool-using agent, not a chatbot. Invoke exactly one registered tool now (use Comment to post an observation, or EnterSleep if finished).{violationBudget.Notice}"));
                continue;
            }

            noToolTurnCount = 0;

            var primaryCall = toolCalls[0];
            var primaryOutput = ExecuteTrackedSynchronousTool(
                primaryCall.Name,
                primaryCall.Arguments,
                EstimateChars(messages),
                napLockActive,
                token);

            var sleepRequest = _tools.ConsumePendingSleepRequest();
            if (sleepRequest is not null)
            {
                var sleepResults = new List<AIContent>
                {
                    new FunctionResultContent(primaryCall.CallId, primaryOutput)
                };
                messages.Add(new ChatMessage(ChatRole.Tool, sleepResults));
                return new AwakeEpisodeResult(
                    primaryOutput,
                    "AGENT_SLEEP",
                    sleepRequest.WakeObjective,
                    sleepRequest.DurationMinutes,
                    FatalLlmError: false);
            }

            var postTurnBudget = ApplyTokenBudgetPolicy(
                episode,
                step,
                maxSteps,
                configuredWrapUpSteps,
                chatOptions,
                ref softWarningSent,
                ref napLockActive,
                ref wrapUpTurnsRemaining,
                ref napLockReason,
                ref effectiveStepLimit);

            var toolResultContents = new List<AIContent>
            {
                new FunctionResultContent(primaryCall.CallId, primaryOutput + postTurnBudget.Notice)
            };

            for (int i = 1; i < toolCalls.Count; i++)
            {
                toolResultContents.Add(new FunctionResultContent(
                    toolCalls[i].CallId,
                    "DEFERRED: Kestrel executes strictly one synchronous tool per turn. Re-issue on the next turn if still needed."));
            }

            messages.Add(new ChatMessage(ChatRole.Tool, toolResultContents));

            if (postTurnBudget.ForceSleepNow)
            {
                return new AwakeEpisodeResult(
                    primaryOutput,
                    "TOKEN_LIMIT_SLEEP",
                    "Resume work cleanly after nap-time token limit.",
                    _chrono.MinSleepMinutes,
                    FatalLlmError: false);
            }

            (lastResult, sameResultCount) = UpdateProgress(primaryOutput, lastResult, sameResultCount);
            if (sameResultCount >= 3)
            {
                return new AwakeEpisodeResult(
                    lastResult,
                    "NO_PROGRESS",
                    "Reassess objective due to repeated identical tool outputs.",
                    _chrono.MinSleepMinutes,
                    FatalLlmError: false);
            }
        }

        return new AwakeEpisodeResult(
            lastResult,
            napLockActive ? "TOKEN_LIMIT_SLEEP" : endReason,
            napLockActive ? "Resume work cleanly after nap-time token limit." : nextObjective,
            _chrono.MinSleepMinutes,
            FatalLlmError: false);
    }

    private (string Notice, bool ForceSleepNow) ApplyTokenBudgetPolicy(
        int episode,
        int step,
        int maxSteps,
        int configuredWrapUpSteps,
        ChatOptions chatOptions,
        ref bool softWarningSent,
        ref bool napLockActive,
        ref int wrapUpTurnsRemaining,
        ref string napLockReason,
        ref int effectiveStepLimit)
    {
        var snap = _tokens.GetSnapshot();
        var budget = _tokens.EvaluateBudget(snap);

        if (!napLockActive && budget.IsLockdown)
        {
            napLockActive = true;
            napLockReason = budget.TriggerDetail;
            wrapUpTurnsRemaining = configuredWrapUpSteps;
            chatOptions.Tools = [.. _tools.WrapUpOnly];
            effectiveStepLimit = Math.Min(maxSteps + configuredWrapUpSteps, step + configuredWrapUpSteps);

            _bus.Emit("AGENT_TOKEN_BUDGET_ALERT", new
            {
                level = "LOCKDOWN",
                episode,
                step,
                reason = napLockReason,
                wrapUpSteps = wrapUpTurnsRemaining
            });

            var notice =
                $"\n\n[HARNESS NAP TIME — LOCKDOWN]: Token limit reached ({napLockReason}). " +
                "All read/fetch/explore tools are now locked. Only output/commit and sleep tools remain available " +
                "(WriteFile, AppendFile, EditFile, SetState, WriteJournalEntry, Comment, RenderDocument, ZipFiles, SendEmail, EnterSleep). " +
                $"Commit your progress/notes/email and call EnterSleep within {wrapUpTurnsRemaining} step(s), or the harness will force sleep.";
            return (notice, false);
        }

        if (napLockActive)
        {
            wrapUpTurnsRemaining--;
            if (wrapUpTurnsRemaining <= 0)
            {
                _bus.Emit("AGENT_TOKEN_BUDGET_ALERT", new
                {
                    level = "FORCED_SLEEP",
                    episode,
                    step,
                    reason = napLockReason
                });
                return (string.Empty, true);
            }

            var notice =
                $"\n\n[HARNESS NAP TIME]: Wrap-up lockdown active ({napLockReason}). " +
                $"Remaining wrap-up step(s) before forced sleep: {wrapUpTurnsRemaining}. Finish committing and call EnterSleep.";
            return (notice, false);
        }

        if (!softWarningSent && budget.IsDrowsy)
        {
            softWarningSent = true;
            _bus.Emit("AGENT_TOKEN_BUDGET_ALERT", new
            {
                level = "DROWSY",
                episode,
                step,
                reason = budget.TriggerDetail
            });

            var notice =
                $"\n\n[HARNESS NOTICE — GETTING DROWSY]: {budget.TriggerDetail}. " +
                "Start wrapping up: finish your current action, commit files/state/journal (and email if needed), and call EnterSleep soon before read/explore tools lock.";
            return (notice, false);
        }

        return (string.Empty, false);
    }

    private string ExecuteTrackedSynchronousTool(
        string toolName,
        IDictionary<string, object?>? args,
        int promptChars,
        bool napLockActive,
        CancellationToken token)
    {
        if (napLockActive && !_tools.IsAllowedDuringWrapUp(toolName))
        {
            return $"ERR_TOOL_LOCKED_NAP_TIME: '{toolName}' is locked during nap-time wrap-up. " +
                   "Use only WriteFile, AppendFile, EditFile, SetState, WriteJournalEntry, Comment, RenderDocument, ZipFiles, SendEmail, or EnterSleep.";
        }

        var output = _tools.InvokeSynchronous(toolName, args, token);
        var inputText = SerializeForBudget(args);
        UpdateContextBudget($"AgentLoop.{toolName}", promptChars, inputText.Length, output.Length);
        return output;
    }

    private List<ChatMessage> BuildInitialConversation(string objective, WakeSnapshot wake)
    {
        var nowLocal = DateTimeOffset.Now;
        var userPrompt =
            $"Wake time (Local): {nowLocal:yyyy-MM-dd HH:mm:ss zzz} ({TimeZoneInfo.Local.Id})\n" +
            $"Wake time (UTC): {nowLocal.ToUniversalTime():O}\n" +
            $"Wake reason: {wake.WakeReason}\n" +
            $"Current objective: {objective}\n" +
            $"Persisted wake objective: {wake.WakeObjective}\n" +
            $"Sleep bounds: {_chrono.MinSleepMinutes:F1}m .. {_chrono.MaxSleepMinutes:F1}m\n\n" +
            $"Recent journal:\n{(string.IsNullOrWhiteSpace(wake.RecentJournal) ? "(empty)" : wake.RecentJournal)}\n\n" +
            $"Persisted state:\n{wake.StateSummary}";

        var systemPrompt = _identity.BuildSystemPrompt(CoreProtocolPrompt);

        return
        [
            new ChatMessage(ChatRole.System, systemPrompt),
            new ChatMessage(ChatRole.User, userPrompt)
        ];
    }

    private WakeSnapshot CaptureWakeSnapshot(string wakeReason)
    {
        var stateJson = _memory.GetAllState();
        var recentJournal = _memory.ReadJournalEntries(8);
        var wakeObjective = _memory.TryGetStateString("wake_objective") ?? "Continue autonomous observation and maintenance.";

        return new WakeSnapshot(
            wakeObjective,
            wakeReason,
            Clip(recentJournal, 2000) ?? string.Empty,
            Clip(stateJson, 2000) ?? "{}");
    }

    private void PersistEpisodeSummary(
        int episode,
        string objective,
        AwakeEpisodeResult result,
        WakeTokenSnapshot tokens)
    {
        var summary = new
        {
            episode,
            objective,
            result = result.Reason,
            last = Clip(result.LastResult),
            requestedSleepMinutes = result.RequestedSleepMinutes,
            nextObjective = result.NextObjective,
            tokens = new
            {
                turns = tokens.Turns,
                subCalls = tokens.SubCalls,
                lastContextInput = tokens.LastContextInputTokens,
                peakContextInput = tokens.PeakContextInputTokens,
                wakeInput = tokens.WakeInputTokens,
                wakeOutput = tokens.WakeOutputTokens,
                wakeTotal = tokens.WakeTotalTokens
            },
            utc = DateTimeOffset.UtcNow.ToString("O")
        };

        _memory.SetState("last_episode_summary", JsonSerializer.Serialize(summary));
        _memory.WriteAuditEntry(
            "LOOP",
            $"Episode {episode} ended ({result.Reason}). Sleep={result.RequestedSleepMinutes?.ToString("F2") ?? "none"}m. " +
            $"Tokens: wake={tokens.WakeTotalTokens:N0} (in={tokens.WakeInputTokens:N0}, out={tokens.WakeOutputTokens:N0}, peakCtx={tokens.PeakContextInputTokens:N0}). " +
            $"Next: {result.NextObjective}");
    }

    private static (string? Last, int SameCount) UpdateProgress(string output, string? lastResult, int sameCount)
    {
        var nextCount = string.Equals(output, lastResult, StringComparison.Ordinal) ? sameCount + 1 : 0;
        return (output, nextCount);
    }

    private static void TrimHistoryIfNeeded(List<ChatMessage> messages, int maxContextMessages)
    {
        var limit = Math.Max(8, maxContextMessages);
        while (messages.Count > limit && messages.Count > 3)
        {
            messages.RemoveAt(2);
            while (messages.Count > 2 && messages[2].Role == ChatRole.Tool)
            {
                messages.RemoveAt(2);
            }
        }
    }

    private static int EstimateChars(List<ChatMessage> messages)
    {
        int total = 0;
        foreach (var msg in messages)
        {
            foreach (var content in msg.Contents)
            {
                if (content is TextContent tc && tc.Text is not null)
                    total += tc.Text.Length;
                else if (content is FunctionResultContent frc && frc.Result is string rs)
                    total += rs.Length;
            }
        }
        return total;
    }

    private static bool TryParseFallbackTextToolCall(
        string? text,
        out string toolName,
        out Dictionary<string, object?>? args)
    {
        toolName = string.Empty;
        args = null;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var trimmed = text.Trim();
        if (!trimmed.StartsWith('{') || !trimmed.EndsWith('}')) return false;

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            if (!doc.RootElement.TryGetProperty("tool", out var toolEl)) return false;
            var parsedTool = toolEl.GetString();
            if (string.IsNullOrWhiteSpace(parsedTool)) return false;

            toolName = parsedTool.Trim();
            if (doc.RootElement.TryGetProperty("args", out var argsEl) && argsEl.ValueKind == JsonValueKind.Object)
            {
                args = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (var prop in argsEl.EnumerateObject())
                {
                    args[prop.Name] = prop.Value.ValueKind switch
                    {
                        JsonValueKind.String => prop.Value.GetString(),
                        JsonValueKind.Number when prop.Value.TryGetInt64(out var l) => l,
                        JsonValueKind.Number when prop.Value.TryGetDouble(out var d) => d,
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        JsonValueKind.Null => null,
                        _ => prop.Value.GetRawText()
                    };
                }
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void UpdateContextBudget(string toolName, int promptChars, int inputChars, int outputChars)
    {
        lock (_gate)
        {
            if (!_contextByTool.TryGetValue(toolName, out var stats))
                stats = new ToolContextStats();

            stats.Invocations++;
            stats.PromptChars += promptChars;
            stats.InputChars += inputChars;
            stats.OutputChars += outputChars;
            _contextByTool[toolName] = stats;

            _bus.Emit("AGENT_CONTEXT_BUDGET", new
            {
                tool = toolName,
                invocations = stats.Invocations,
                promptChars = stats.PromptChars,
                inputChars = stats.InputChars,
                outputChars = stats.OutputChars,
                totalChars = stats.TotalChars,
                utc = DateTimeOffset.UtcNow
            });
        }
    }

    private static string SerializeForBudget(object? value)
    {
        if (value is null) return "null";
        if (value is string s) return s;
        try
        {
            return JsonSerializer.Serialize(value);
        }
        catch
        {
            return value.ToString() ?? string.Empty;
        }
    }

    private static string? Clip(string? value, int maxLen = 220)
    {
        if (string.IsNullOrEmpty(value)) return value;
        return value.Length <= maxLen ? value : value[..maxLen] + "...";
    }

    public void Dispose() => Stop("DISPOSE");

    private readonly record struct WakeSnapshot(string WakeObjective, string WakeReason, string RecentJournal, string StateSummary);
    private readonly record struct AwakeEpisodeResult(
        string? LastResult,
        string Reason,
        string NextObjective,
        double? RequestedSleepMinutes,
        bool FatalLlmError);

    private sealed class ToolContextStats
    {
        public int Invocations { get; set; }
        public int PromptChars { get; set; }
        public int InputChars { get; set; }
        public int OutputChars { get; set; }
        public int TotalChars => PromptChars + InputChars + OutputChars;
    }
}
