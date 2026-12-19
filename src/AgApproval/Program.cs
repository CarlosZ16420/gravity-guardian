using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgApproval;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        Console.InputEncoding = Encoding.UTF8; Console.OutputEncoding = new UTF8Encoding(false);
        var command = args.FirstOrDefault() ?? "help";
        Settings? failureSettings=null;
        JsonNode? failurePayload=null;
        string config = Option(args, "--config") ?? StorageLayout.DefaultConfigPath();
        try
        {
            if (command == "detect")
            {
                string? agOpt = Option(args, "--antigravity");
                string? orcaOpt = Option(args, "--orca");
                string? geminiRoot = Option(args, "--gemini-root");
                string? dataDir = Option(args, "--data-dir");
                bool skipLogin = args.Contains("--skip-login-check");
                Console.WriteLine(Json.Encode(EnvironmentDiscovery.DetectAll(agOpt, geminiRoot, dataDir, skipLogin, Option(args, "--config"), orcaOpt)));
                return 0;
            }
            if (command == "stats")
            {
                var dataDir = ResolveDataDir(args, config);
                var pricingPath = ResolvePricingPath(args, config);
                Console.WriteLine(Json.Encode(UsageStats.Compute(dataDir, pricingPath, customRange: StatsDateRange(args))));
                return 0;
            }
            if (command == "compact-logs")
            {
                var dataDir = ResolveDataDir(args, config);
                Console.WriteLine(Json.Encode(LogCompactor.Compact(dataDir)));
                return 0;
            }
            if (command is "set-model" or "add-model" or "remove-model")
            {
                config=Path.GetFullPath(config);
                await using var configLock=await LockReviewerConfigAsync(config);
                var doc=JsonNode.Parse(File.ReadAllText(config))?.AsObject()??throw new InvalidDataException("Invalid configuration");
                UpdateReviewerDocument(doc,command,Option(args,"--model")??Option(args,"--id"),Option(args,"--effort"),Option(args,"--name"));
                var candidate=System.Text.Json.JsonSerializer.Deserialize<Settings>(doc,Json.Options)??throw new InvalidDataException("Invalid configuration");
                // Resolve portable paths and validate the entire candidate before replacing the file.
                StorageLayout.FromConfig(config)?.Resolve(candidate);
                candidate.Validate(config);
                var temp=config+"."+Guid.NewGuid().ToString("N")+".tmp";
                try
                {
                    File.WriteAllText(temp,doc.ToJsonString(new System.Text.Json.JsonSerializerOptions{WriteIndented=true}),new UTF8Encoding(false));
                    File.Move(temp,config,overwrite:true);
                }
                finally { File.Delete(temp); }
                bool liveUpdated=false;
                try
                {
                    var reply=await RequestAsync(candidate,new{operation="set_model"},TimeSpan.FromSeconds(2));
                    liveUpdated=JsonNode.Parse(reply)?["ok"]?.GetValue<bool>()==true;
                }
                catch(Exception e)when(e is IOException or TimeoutException or OperationCanceledException){ }
                Console.WriteLine(Json.Encode(new{ok=true,persisted=true,liveUpdated,model=candidate.Model,effort=candidate.Effort,
                    presetModels=Settings.PresetModels,customModels=candidate.CustomModels}));
                return 0;
            }
            if (command == "set-logging")
            {
                await using var configLock=await LockReviewerConfigAsync(Path.GetFullPath(config));
                var enabledRaw = Option(args, "--enabled") ?? throw new InvalidDataException("Missing --enabled <true|false>");
                bool enabled = enabledRaw.ToLowerInvariant() switch
                {
                    "true" or "1" or "yes" => true,
                    "false" or "0" or "no" => false,
                    _ => throw new InvalidDataException("Invalid --enabled value")
                };
                if (!File.Exists(config)) throw new FileNotFoundException("Configuration file not found", config);
                var doc = JsonNode.Parse(File.ReadAllText(config))?.AsObject() ?? throw new InvalidDataException("Invalid configuration");
                doc["enableDetailedLogs"] = enabled;
                var tmp = config + ".logging.tmp";
                File.WriteAllText(tmp, doc.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
                File.Move(tmp, config, overwrite: true);

                var s = Settings.Load(config);
                bool liveUpdated = false;
                try
                {
                    var reply = await RequestAsync(s, new { operation = "set_logging", enabled }, TimeSpan.FromSeconds(2));
                    liveUpdated = JsonNode.Parse(reply)?["ok"]?.GetValue<bool>() == true;
                }
                catch (Exception e) when (e is IOException or TimeoutException or OperationCanceledException) { }
                Console.WriteLine(Json.Encode(new { ok = true, persisted = true, liveUpdated, detailedLogs = s.DetailedLogsActive }));
                return 0;
            }
            if (command == "set-destructive-fuse")
            {
                config = Path.GetFullPath(config);
                await using var configLock = await LockReviewerConfigAsync(config);
                var enabledRaw = Option(args, "--enabled") ?? throw new InvalidDataException("Missing --enabled <true|false>");
                bool enabled = enabledRaw.ToLowerInvariant() switch
                {
                    "true" or "1" or "yes" => true,
                    "false" or "0" or "no" => false,
                    _ => throw new InvalidDataException("Invalid --enabled value")
                };
                var doc = JsonNode.Parse(File.ReadAllText(config))?.AsObject() ?? throw new InvalidDataException("Invalid configuration");
                doc["enableDestructiveCommandFuse"] = enabled;
                var tmp = config + ".fuse.tmp";
                try
                {
                    File.WriteAllText(tmp, doc.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
                    File.Move(tmp, config, overwrite: true);
                }
                finally { File.Delete(tmp); }
                var s = Settings.Load(config);
                bool serviceRunning = IsHostRunning(s);
                bool liveUpdated = false;
                string? liveError = null;
                try
                {
                    var reply = await RequestAsync(s, new { operation = "set_destructive_fuse", enabled }, TimeSpan.FromSeconds(2));
                    serviceRunning = true;
                    liveUpdated = JsonNode.Parse(reply)?["ok"] is JsonValue ok && ok.TryGetValue<bool>(out var accepted) && accepted;
                    if (!liveUpdated) liveError = "Service did not acknowledge the setting";
                }
                catch (Exception e) when (e is IOException or TimeoutException or OperationCanceledException or JsonException)
                {
                    serviceRunning |= IsHostRunning(s);
                    if (serviceRunning) liveError = e.GetType().Name;
                }
                Console.WriteLine(Json.Encode(new { ok = true, persisted = true, serviceRunning, liveUpdated, liveError, enableDestructiveCommandFuse = s.EnableDestructiveCommandFuse }));
                return 0;
            }
            if (command == "set-unattended-mode")
            {
                config = Path.GetFullPath(config);
                await using var configLock = await LockReviewerConfigAsync(config);
                var enabledRaw = Option(args, "--enabled") ?? throw new InvalidDataException("Missing --enabled <true|false>");
                bool enabled = enabledRaw.ToLowerInvariant() switch
                {
                    "true" or "1" or "yes" => true,
                    "false" or "0" or "no" => false,
                    _ => throw new InvalidDataException("Invalid --enabled value")
                };
                var doc = JsonNode.Parse(File.ReadAllText(config))?.AsObject() ?? throw new InvalidDataException("Invalid configuration");
                doc["unattendedMode"] = enabled;
                var tmp = config + ".unattended.tmp";
                try
                {
                    File.WriteAllText(tmp, doc.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
                    File.Move(tmp, config, overwrite: true);
                }
                finally { File.Delete(tmp); }
                var s = Settings.Load(config);
                bool serviceRunning = IsHostRunning(s);
                bool liveUpdated = false;
                string? liveError = null;
                try
                {
                    var reply = await RequestAsync(s, new { operation = "set_unattended_mode", enabled }, TimeSpan.FromSeconds(2));
                    serviceRunning = true;
                    liveUpdated = JsonNode.Parse(reply)?["ok"] is JsonValue ok && ok.TryGetValue<bool>(out var accepted) && accepted;
                    if (!liveUpdated) liveError = "Service did not acknowledge the setting";
                }
                catch (Exception e) when (e is IOException or TimeoutException or OperationCanceledException or JsonException)
                {
                    serviceRunning |= IsHostRunning(s);
                    if (serviceRunning) liveError = e.GetType().Name;
                }
                Console.WriteLine(Json.Encode(new { ok = true, persisted = true, serviceRunning, liveUpdated, liveError, unattendedMode = s.UnattendedMode }));
                return 0;
            }
            if (command == "set-host-takeover")
            {
                config = Path.GetFullPath(config);
                await using var configLock = await LockReviewerConfigAsync(config);
                var hostRaw = Option(args, "--host") ?? throw new InvalidDataException("Missing --host <antigravity|orca>");
                var host = hostRaw.Trim().ToLowerInvariant();
                if (host is not ("antigravity" or "orca"))
                    throw new InvalidDataException("Invalid --host value (expected antigravity or orca)");
                var enabledRaw = Option(args, "--enabled") ?? throw new InvalidDataException("Missing --enabled <true|false>");
                bool enabled = enabledRaw.ToLowerInvariant() switch
                {
                    "true" or "1" or "yes" => true,
                    "false" or "0" or "no" => false,
                    _ => throw new InvalidDataException("Invalid --enabled value")
                };
                if (!File.Exists(config)) throw new FileNotFoundException("Configuration file not found", config);
                var doc = JsonNode.Parse(File.ReadAllText(config))?.AsObject() ?? throw new InvalidDataException("Invalid configuration");
                doc[host == "orca" ? "takeoverOrca" : "takeoverAntigravity"] = enabled;
                var tmp = config + ".host-takeover.tmp";
                try
                {
                    File.WriteAllText(tmp, doc.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
                    File.Move(tmp, config, overwrite: true);
                }
                finally { File.Delete(tmp); }
                var s = Settings.Load(config);
                bool serviceRunning = IsHostRunning(s);
                bool liveUpdated = false;
                string? liveError = null;
                try
                {
                    var reply = await RequestAsync(s, new { operation = "set_host_takeover", host, enabled }, TimeSpan.FromSeconds(2));
                    serviceRunning = true;
                    liveUpdated = JsonNode.Parse(reply)?["ok"] is JsonValue ok && ok.TryGetValue<bool>(out var accepted) && accepted;
                    if (!liveUpdated) liveError = "Service did not acknowledge the setting";
                }
                catch (Exception e) when (e is IOException or TimeoutException or OperationCanceledException or JsonException)
                {
                    serviceRunning |= IsHostRunning(s);
                    if (serviceRunning) liveError = e.GetType().Name;
                }
                if (!liveUpdated)
                    ProtectedPathDelegation.TrySync(s, hostActive: false, config);
                Console.WriteLine(Json.Encode(new { ok = true, persisted = true, serviceRunning, liveUpdated, liveError, host,
                    takeoverAntigravity = s.TakeoverAntigravity, takeoverOrca = s.TakeoverOrca }));
                return 0;
            }
            if (command is "set-mcp-bypass" or "add-mcp-allow" or "remove-mcp-allow" or "set-workspace-write-delegation" or "set-sandboxed-command-delegation" or "set-web-search-delegation")
            {
                config = Path.GetFullPath(config);
                await using var configLock = await LockReviewerConfigAsync(config);
                if (!File.Exists(config)) throw new FileNotFoundException("Configuration file not found", config);
                bool? enabled = null;
                string? pattern = null;
                if (command is "add-mcp-allow" or "remove-mcp-allow")
                {
                    pattern = Option(args, "--pattern") ?? throw new InvalidDataException("Missing --pattern <pattern>");
                }
                else
                {
                    var enabledRaw = Option(args, "--enabled") ?? throw new InvalidDataException("Missing --enabled <true|false>");
                    enabled = enabledRaw.ToLowerInvariant() switch
                    {
                        "true" or "1" or "yes" => true,
                        "false" or "0" or "no" => false,
                        _ => throw new InvalidDataException("Invalid --enabled value")
                    };
                }
                var doc = JsonNode.Parse(File.ReadAllText(config))?.AsObject() ?? throw new InvalidDataException("Invalid configuration");
                UpdateRoutingPolicyDocument(doc, command, pattern, enabled);
                var candidate = System.Text.Json.JsonSerializer.Deserialize<Settings>(doc, Json.Options) ?? throw new InvalidDataException("Invalid configuration");
                StorageLayout.FromConfig(config)?.Resolve(candidate);
                candidate.Validate(config);
                var temp = config + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllText(temp, doc.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
                    File.Move(temp, config, overwrite: true);
                }
                finally { File.Delete(temp); }
                bool serviceRunning = IsHostRunning(candidate);
                bool liveUpdated = false;
                string? liveError = null;
                try
                {
                    var reply = await RequestAsync(candidate, new { operation = "set_routing_policy" }, TimeSpan.FromSeconds(2));
                    serviceRunning = true;
                    liveUpdated = JsonNode.Parse(reply)?["ok"] is JsonValue ok && ok.TryGetValue<bool>(out var accepted) && accepted;
                    if (!liveUpdated) liveError = "Service did not acknowledge the setting";
                }
                catch (Exception e) when (e is IOException or TimeoutException or OperationCanceledException or JsonException)
                {
                    serviceRunning |= IsHostRunning(candidate);
                    if (serviceRunning) liveError = e.GetType().Name;
                }
                Console.WriteLine(Json.Encode(new { ok = true, persisted = true, serviceRunning, liveUpdated, liveError,
                    bypassMcpReview = candidate.BypassMcpReview, mcpAllowlist = candidate.McpAllowlist,
                    delegateWorkspaceWrites = candidate.DelegateWorkspaceWrites,
                    delegateSandboxedCommands = candidate.DelegateSandboxedCommands,
                    delegateWebSearch = candidate.DelegateWebSearch }));
                return 0;
            }
            if (command == "set-protected-delegation")
            {
                await using var configLock=await LockReviewerConfigAsync(Path.GetFullPath(config));
                var enabledRaw = Option(args, "--enabled") ?? throw new InvalidDataException("Missing --enabled <true|false>");
                bool enabled = enabledRaw.ToLowerInvariant() switch
                {
                    "true" or "1" or "yes" => true,
                    "false" or "0" or "no" => false,
                    _ => throw new InvalidDataException("Invalid --enabled value")
                };
                if (!File.Exists(config)) throw new FileNotFoundException("Configuration file not found", config);
                var doc = JsonNode.Parse(File.ReadAllText(config))?.AsObject() ?? throw new InvalidDataException("Invalid configuration");
                doc["delegateProtectedPaths"] = enabled;
                var tmp = config + ".delegation.tmp";
                File.WriteAllText(tmp, doc.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
                File.Move(tmp, config, overwrite: true);

                var s = Settings.Load(config);
                bool liveUpdated = false;
                try
                {
                    var reply = await RequestAsync(s, new { operation = "set_protected_delegation", enabled }, TimeSpan.FromSeconds(2));
                    liveUpdated = JsonNode.Parse(reply)?["ok"]?.GetValue<bool>() == true;
                }
                catch (Exception e) when (e is IOException or TimeoutException or OperationCanceledException) { }
                if (!liveUpdated)
                    ProtectedPathDelegation.TrySync(s, hostActive: false, config);
                Console.WriteLine(Json.Encode(new { ok = true, persisted = true, liveUpdated, delegateProtectedPaths = s.DelegateProtectedPaths,
                    activeProtectedGrants = ProtectedPathDelegation.ReadOwnedGrants(s.DataDirectory).OrderBy(x => x, StringComparer.Ordinal).ToArray() }));
                return 0;
            }
            var settings = Settings.Read(config);
            if (command == "takeover")
            {
                if (args.Contains("--enabled"))
                {
                    if (!bool.TryParse(Option(args, "--enabled"), out bool enabled))
                        throw new InvalidDataException("Expected --enabled <true|false>");
                    settings.SetTakeoverEnabled(enabled);
                    bool hostOnline = false;
                    if (enabled)
                    {
                        try
                        {
                            settings.Validate(config);
                            var running = JsonNode.Parse(await RequestAsync(settings, new { operation = "status" }, TimeSpan.FromSeconds(1)));
                            hostOnline = Json.Text(running, "status") == "running";
                        }
                        catch (Exception e) when (e is IOException or TimeoutException or OperationCanceledException or InvalidDataException or System.Text.Json.JsonException) { }
                    }
                    ProtectedPathDelegation.TrySync(settings, hostActive: enabled && hostOnline, config);
                }
                Console.WriteLine(Json.Encode(new { takeoverEnabled = settings.IsTakeoverEnabled() }));
                return 0;
            }
            if (command is ("review" or "chat" or "session" or "post") &&
                (!settings.IsTakeoverEnabled() || (!settings.TakeoverAntigravity && !settings.TakeoverOrca)))
            {
                if (ProtectedPathDelegation.HasOwnedGrants(settings.DataDirectory))
                    ProtectedPathDelegation.TryRevoke(settings);
                // Consume the hook payload without parsing it, including large requests written to the pipe.
                using var input = Console.OpenStandardInput();
                await input.CopyToAsync(Stream.Null);
                Console.WriteLine(command == "review" ? "{\"decision\":\"allow\"}" : "{}");
                return 0;
            }
            settings.Validate(config);
            failureSettings=settings;
            if (command == "check-guardian")
            {
                await using var reviewer = new NativeGuardianReviewer(settings, new Policy(settings.PolicyDirectory));
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await reviewer.CheckHandshakeAsync(timeout.Token);
                Console.WriteLine("{\"ok\":true}");
                return 0;
            }
            if (command == "chat")
            {
                using var input = Console.OpenStandardInput();
                await input.CopyToAsync(Stream.Null);
                Console.WriteLine("{}");
                return 0;
            }
            if (command == "host") { await HostAsync(settings, config); return 0; }
            if (command == "ensure") { await EnsureAsync(settings, config); return 0; }
            if (command == "supervise")
            {
                while (!File.Exists(Path.Combine(settings.DataDirectory,"uninstalled")))
                {
                    try
                    {
                        var current = File.Exists(config) ? Settings.Read(config) : settings;
                        current.Validate(config);
                        await EnsureAsync(current, config);
                        ProtectedPathDelegation.TrySync(current, hostActive: true, config);
                    }
                    catch (Exception e) when (e is IOException or InvalidOperationException or InvalidDataException or System.Text.Json.JsonException)
                    {
                        ProtectedPathDelegation.TryRevoke(settings);
                        Console.Error.WriteLine(e.GetType().Name);
                    }
                    await Task.Delay(2000);
                }
                ProtectedPathDelegation.TryRevoke(settings);
                return 0;
            }
            if (command == "status") { Console.WriteLine(await RequestAsync(settings, new { operation = "status" }, TimeSpan.FromSeconds(3))); return 0; }
            if(command=="native-state")
            {
                using var ct=new CancellationTokenSource(TimeSpan.FromSeconds(6));
                var payload=JsonNode.Parse(await Json.ReadBoundedAsync(Console.In,settings.MaxInputBytes,ct.Token))!;
                var state=await AntigravityState.ReadAsync(settings,Json.Text(payload,"conversationId")!,payload["stepIdx"]!.GetValue<int>(),payload["toolCall"]!.AsObject(),ct.Token);
                var refresh=await AntigravityState.ReadAsync(settings,Json.Text(payload,"conversationId")!,payload["stepIdx"]!.GetValue<int>(),payload["toolCall"]!.AsObject(),ct.Token);
                Console.WriteLine(Json.Encode(new{snapshot=refresh,refreshMatched=ReviewAdapter.Canonical(state)==ReviewAdapter.Canonical(refresh),queryCount=2,modelCalled=false}));return 0;
            }
            if (command == "stop") { Console.WriteLine(await RequestAsync(settings, new { operation = "stop" }, TimeSpan.FromSeconds(3))); return 0; }
            if (command == "review")
            {
                var hookDeadline=DateTimeOffset.UtcNow.AddSeconds(settings.HookTimeoutSeconds);
                using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(settings.HookTimeoutSeconds));
                var raw = await Json.ReadBoundedAsync(Console.In, settings.MaxInputBytes, ct.Token);
                var payload = JsonNode.Parse(raw) ?? throw new InvalidDataException("Invalid Hook input");
                var host = ConversationRoots.IdentifyHost(payload, settings);
                if (!settings.IsHostTakeoverEnabled(host))
                {
                    Console.WriteLine("{\"decision\":\"allow\"}");
                    return 0;
                }
                failurePayload=payload;
                var result = await RequestAsync(settings, new { operation = "review", payload, deadlineUnixMs=hookDeadline.ToUnixTimeMilliseconds() },ct.Token);
                var response = System.Text.Json.JsonSerializer.Deserialize<GateResponse>(result, Json.Options) ?? throw new InvalidDataException("Invalid host response");
                if (response.Decision is not ("deny" or "auto_approve" or "force_ask" or "allow" or "ask")) throw new InvalidDataException("Unknown host decision");
                await FinalizeClientResponseAsync(settings, config, payload, response, ct.Token);
                return 0;
            }
            if (command == "session")
            {
                using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var input = await Json.ReadBoundedAsync(Console.In, settings.MaxInputBytes, ct.Token);
                var p = JsonNode.Parse(input);
                if (!settings.IsHostTakeoverEnabled(ConversationRoots.IdentifyHost(p, settings)))
                {
                    Console.WriteLine("{}");
                    return 0;
                }
                await Audit.AppendAsync(settings, new { at = DateTimeOffset.UtcNow, @event = "session_start", conversationId = Json.Text(p,"conversationId") }, ct.Token);
                Console.WriteLine("{}"); return 0;
            }
            if (command == "post")
            {
                using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var p = JsonNode.Parse(await Json.ReadBoundedAsync(Console.In, settings.MaxInputBytes, ct.Token));
                if (!settings.IsHostTakeoverEnabled(ConversationRoots.IdentifyHost(p, settings)))
                {
                    Console.WriteLine("{}");
                    return 0;
                }
                object completedEvent = settings.DetailedLogsActive
                    ? new { at = DateTimeOffset.UtcNow, @event = "tool_completed", conversationId = Json.Text(p,"conversationId"),
                        stepIdx = p?["stepIdx"]?.GetValue<int>(), tool = Json.Text(p?["toolCall"],"name"), toolIdentity=ToolIdentity(p), hadError = !string.IsNullOrEmpty(Json.Text(p,"error")), payload=p }
                    : new { at = DateTimeOffset.UtcNow, @event = "tool_completed", conversationId = Json.Text(p,"conversationId"),
                        stepIdx = p?["stepIdx"]?.GetValue<int>(), tool = Json.Text(p?["toolCall"],"name"), toolIdentity=ToolIdentity(p), hadError = !string.IsNullOrEmpty(Json.Text(p,"error")) };
                await Audit.AppendAsync(settings, completedEvent, ct.Token);
                Console.WriteLine("{}"); return 0;
            }
            Console.Error.WriteLine("Usage: gravity-guardian <host|ensure|review|status|stop|session|post|detect|stats|set-model --model <id> --effort <level>|add-model --id <id> [--name <name>]|remove-model --id <id>|set-logging|set-protected-delegation|set-destructive-fuse|set-unattended-mode|set-host-takeover|set-mcp-bypass|add-mcp-allow --pattern <pattern>|remove-mcp-allow --pattern <pattern>|set-workspace-write-delegation|set-sandboxed-command-delegation|set-web-search-delegation|compact-logs|takeover> --config <absolute-file>");
            return 2;
        }
        catch (Exception e)
        {
            if (command == "review")
            {
                var failure = e is InvalidDataException && (e.Message is "Input too large" or "IPC message too large") && failureSettings != null
                    ? GateResponse.OversizedForAgentRetry("", "", $"Hook payload or encoded local frame exceeds the single-request limit ({failureSettings.MaxInputBytes} input bytes)")
                    : failurePayload != null
                        ? GateResponse.Failure("", "", "Approval service unavailable or invalid host response.","reviewer_unavailable")
                        : GateResponse.Failure("", "", "Invalid Hook input or configuration.");
                if(failureSettings!=null)
                {
                    if (failure.ReasonCode == "reviewer_unavailable")
                        ProtectedPathDelegation.TryRevoke(failureSettings);
                    object failEvent = failureSettings.DetailedLogsActive
                        ? new {at=DateTimeOffset.UtcNow,@event="hook_review_failed",error=e.GetType().Name,decision=failure.Decision,hookResponse=failure.HookOutput,payload=failurePayload}
                        : new {at=DateTimeOffset.UtcNow,@event="hook_review_failed",error=e.GetType().Name,decision=failure.Decision,conversationId=Json.Text(failurePayload,"conversationId"),stepIdx=failurePayload?["stepIdx"]?.DeepClone(),tool=Json.Text(failurePayload?["toolCall"],"name")};
                    try { await Audit.AppendAsync(failureSettings, failEvent, CancellationToken.None); }
                    catch(Exception logError) when(logError is IOException or UnauthorizedAccessException){Console.Error.WriteLine("Cannot persist hook failure log");}
                }
                Console.WriteLine(Json.Encode(failure.HookOutput));
                Console.Error.WriteLine(e.GetType().Name + ": " + e.Message); return 0;
            }
            if (command is "session" or "post" or "chat") { Console.WriteLine("{}"); Console.Error.WriteLine(e.GetType().Name); return 0; }
            Console.Error.WriteLine(e.GetType().Name + ": " + e.Message); return 1;
        }
    }

    internal static bool IsUnattendedEnabledOnDisk(Settings settings, string configPath)
    {
        try
        {
            using var file = new FileStream(configPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var doc = JsonNode.Parse(file) as JsonObject;
            if (doc == null) return settings.UnattendedMode;
            if (!doc.ContainsKey("unattendedMode")) return false;
            return doc["unattendedMode"] is JsonValue value && value.TryGetValue<bool>(out var enabled)
                ? enabled : settings.UnattendedMode;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        { return settings.UnattendedMode; }
    }

    internal static async Task<GateResponse> FinalizeClientResponseAsync(Settings settings, string configPath, JsonNode payload,
        GateResponse response, CancellationToken ct, Func<Task>? afterIpcBeforeEmit = null)
    {
        async Task RecordHookDecisionAsync()
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(250);
            await Audit.TryAppendAsync(settings, new { at = DateTimeOffset.UtcNow, @event = "hook_decision", requestId = response.RequestId,
                conversationId = Json.Text(payload, "conversationId"), stepIdx = payload["stepIdx"]?.DeepClone(), toolIdentity = ToolIdentity(payload),
                hookDecision = response.Decision, reasonCode = response.ReasonCode }, deadline.Token);
        }
        var current = ReviewGate.ApplyUnattendedMode(IsUnattendedEnabledOnDisk(settings, configPath), response);
        if (!ReferenceEquals(current, response))
        {
            response = current;
            await ReviewGate.AuditUnattendedOverrideAsync(settings, response);
        }
        await RecordHookDecisionAsync();
        if (afterIpcBeforeEmit != null) await afterIpcBeforeEmit();
        // The CLI persists this flag before acknowledging enable. Re-read after
        // the client audit wait, with no further await before stdout unless we
        // have already converted the response to a stable denial.
        current = ReviewGate.ApplyUnattendedMode(IsUnattendedEnabledOnDisk(settings, configPath), response);
        if (!ReferenceEquals(current, response))
        {
            response = current;
            await ReviewGate.AuditUnattendedOverrideAsync(settings, response);
            await RecordHookDecisionAsync();
        }
        ct.ThrowIfCancellationRequested();
        Console.WriteLine(Json.Encode(response.HookOutput));
        return response;
    }

    // The host owns this exclusive lock throughout its lifetime, even when IPC is unavailable.
    private static bool IsHostRunning(Settings settings)
    {
        try
        {
            using var probe = new FileStream(Path.Combine(settings.DataDirectory, settings.PipeName + ".lock"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return false;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
    }

    public static async Task<string> RequestAsync(Settings settings, object request, TimeSpan timeout)
    {
        using var ct = new CancellationTokenSource(timeout);
        return await RequestAsync(settings,request,ct.Token);
    }
    private static async Task<string> RequestAsync(Settings settings,object request,CancellationToken ct)
    {
        var frame = EncodeIpcFrame(request, settings.MaxInputBytes);
        using var pipe = new NamedPipeClientStream(".", settings.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(ct);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
        using var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, true);
        await writer.WriteLineAsync(frame.AsMemory(), ct);
        return await ReadLineAsync(reader, IpcFrameLimit(settings.MaxInputBytes), ct);
    }

    public static int IpcFrameLimit(int maxInputBytes) => checked(maxInputBytes + 16384);
    public static string EncodeIpcFrame(object request, int maxInputBytes)
    {
        var frame = System.Text.Json.JsonSerializer.Serialize(request, Json.IpcOptions);
        if (Encoding.UTF8.GetByteCount(frame) > IpcFrameLimit(maxInputBytes))
            throw new InvalidDataException("IPC message too large");
        return frame;
    }

    public static async Task<string> ReadLineAsync(StreamReader reader, int maxBytes, CancellationToken ct)
    {
        // A bounded framing reader also protects the long-lived host from oversized IPC messages.
        var result = new StringBuilder(); var one = new char[1]; int bytes = 0;bool high=false;
        while (await reader.ReadAsync(one.AsMemory(), ct) > 0)
        {
            if (one[0] == '\n') return result.ToString();
            var c=one[0];
            result.Append(c);bytes+=c<=0x7f?1:c<=0x7ff?2:high&&char.IsLowSurrogate(c)?1:3;
            high=char.IsHighSurrogate(c);
            if (bytes > maxBytes) throw new InvalidDataException("IPC message too large");
        }
        throw new EndOfStreamException("IPC connection ended without a complete message");
    }

    private static async Task EnsureAsync(Settings settings, string config)
    {
        if (File.Exists(Path.Combine(settings.DataDirectory,"uninstalled"))) throw new InvalidOperationException("Plugin has been uninstalled");
        try {
            var running=JsonNode.Parse(await RequestAsync(settings,new{operation="status"},TimeSpan.FromSeconds(1)))!;
            if(Json.Text(running,"version")!=typeof(Program).Assembly.GetName().Version!.ToString(3)||Json.Text(running,"adapterInstructionHash")!=ReviewAdapter.Hash||
                Json.Text(running,"reviewerBackend")!="NativeGuardian"||Json.Text(running,"guardianProtocol")!=GuardianFacts.Protocol||Json.Text(running,"nativeBridgePolicyHash")!=Json.Hash(GuardianFacts.BridgePolicy))
                throw new InvalidDataException("Running approval service differs from the installed package; fully exit Antigravity and restart");
            if (settings.PortableRoot != null && !string.Equals(Json.Text(running, "portableRoot"), settings.PortableRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Running approval service belongs to another portable directory");
            ProtectedPathDelegation.TrySync(settings, hostActive: true, config);
            return;
        }
        catch (Exception e) when (e is IOException or TimeoutException or OperationCanceledException) { }
        // ShellExecute detaches the Windows host from a calling PowerShell pipeline's
        // inherited handles; otherwise invoking Install.ps1 via -File can wait forever.
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = OperatingSystem.IsWindows(), CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = AppContext.BaseDirectory };
        if (string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(Program).Assembly.Location);
        foreach (var arg in new[] { "host", "--config", Path.GetFullPath(config) }) start.ArgumentList.Add(arg);
        Process.Start(start)?.Dispose();
        for (int attempt = 0; attempt < 40; attempt++)
        {
            try { await RequestAsync(settings, new { operation = "status" }, TimeSpan.FromMilliseconds(300)); return; }
            catch (Exception e) when (e is IOException or TimeoutException or OperationCanceledException) { await Task.Delay(100); }
        }
        throw new InvalidOperationException("Approval host did not become ready");
    }

    internal static async Task HostAsync(Settings settings, string? configPath = null)
    {
        Directory.CreateDirectory(settings.DataDirectory);
        FileStream hostLock;
        try { hostLock = new FileStream(Path.Combine(settings.DataDirectory, settings.PipeName + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return; }
        using (hostLock)
        {
            Directory.CreateDirectory(settings.DataDirectory);
            ProtectedPathDelegation.TrySync(settings, hostActive: true, configPath);
            try
            {
                var policy = new Policy(settings.PolicyDirectory);
                await using var reviewer = new NativeGuardianReviewer(settings, policy);
                var gate = new ReviewGate(settings, policy, reviewer);
                using var stop = new CancellationTokenSource();
                var handlers = new List<Task>();
                await Audit.AppendAsync(settings, new { at = DateTimeOffset.UtcNow, @event = "host_start", capabilities=Capabilities(settings,policy.NativeHash), policyHash = policy.NativeHash }, stop.Token);
                while (!stop.IsCancellationRequested)
                {
                    handlers.RemoveAll(t => t.IsCompleted);
                    // The listener itself consumes one of the 16 Windows pipe instances.
                    NamedPipeServerStream? pipe = null;
                    try
                    {
                        if (handlers.Count >= 15) await Task.WhenAny(handlers).WaitAsync(stop.Token);
                        handlers.RemoveAll(t => t.IsCompleted);
                        pipe = new NamedPipeServerStream(settings.PipeName, PipeDirection.InOut, 16, PipeTransmissionMode.Byte,
                            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                        await pipe.WaitForConnectionAsync(stop.Token);
                    }
                    catch (OperationCanceledException) { pipe?.Dispose(); break; }
                    catch (IOException e)
                    {
                        pipe?.Dispose();
                        Console.Error.WriteLine("Approval listener retry: " + e.Message);
                        try { await Task.Delay(1000, stop.Token); }
                        catch (OperationCanceledException) { break; }
                        continue;
                    }
                    handlers.Add(HandleAsync(pipe, settings, gate, stop,policy.NativeHash, configPath));
                }
                await Task.WhenAll(handlers);
            }
            finally
            {
                ProtectedPathDelegation.TryRevoke(settings);
            }
        }
    }

    private static async Task HandleAsync(NamedPipeServerStream pipe, Settings settings, ReviewGate gate, CancellationTokenSource stop,string policyHash, string? configPath = null)
    {
        await using (pipe)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(settings.HookTimeoutSeconds + 2));
            using var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, true);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
            try
            {
                var message = JsonNode.Parse(await ReadLineAsync(reader, IpcFrameLimit(settings.MaxInputBytes), deadline.Token));
                if(Json.Text(message,"operation")=="review"&&message?["deadlineUnixMs"] is JsonValue absolute&&absolute.TryGetValue<long>(out var unixMs))
                {
                    var remaining=Math.Clamp(unixMs-DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()-500,1,settings.HookTimeoutSeconds*1000);
                    deadline.CancelAfter(TimeSpan.FromMilliseconds(remaining));
                }
                object result = Json.Text(message, "operation") switch {
                    "status" => Capabilities(settings,policyHash),
                    "stop" => new { status = "stopping" },
                    "set_logging" => SetLoggingLive(settings, message),
                    "set_model" => SetReviewerLive(settings,configPath),
                    "set_protected_delegation" => SetProtectedDelegationLive(settings, message, configPath),
                    "set_destructive_fuse" => SetDestructiveFuseLive(settings, message),
                    "set_unattended_mode" => await SetUnattendedModeLiveAsync(settings, message),
                    "set_host_takeover" => SetHostTakeoverLive(settings, message, configPath),
                    "set_routing_policy" => SetRoutingPolicyLive(settings, configPath),
                    "stats" => UsageStats.Compute(settings.DataDirectory, ResolvePricingPathFromMessage(Json.Text(message, "pricingPath"))),
                    "review" => await gate.ReviewAsync(message?["payload"] ?? throw new InvalidDataException("Missing payload"), deadline.Token),
                    _ => throw new InvalidDataException("Unknown IPC operation")
                };
                if (result is GateResponse response)
                    await PublishReviewAsync(settings, response, final => writer.WriteLineAsync(EncodeIpcFrame(final, settings.MaxInputBytes).AsMemory(), deadline.Token));
                else
                    await writer.WriteLineAsync(EncodeIpcFrame(result, settings.MaxInputBytes).AsMemory(), deadline.Token);
                if (Json.Text(message, "operation") == "stop") stop.Cancel();
            }
            catch (Exception e) when (e is IOException or InvalidDataException or OperationCanceledException or System.Text.Json.JsonException)
            { /* Connection failure never produces an approval. Hook client returns a blocking failure. */ }
        }
    }

    private static string? Option(string[] args, string name)
    {
        int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
    private static async Task<FileStream> LockReviewerConfigAsync(string config)
    {
        for(int attempt=0;;attempt++)
        {
            try { return new FileStream(config+".reviewer.lock",FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None); }
            catch(IOException)when(attempt<100){await Task.Delay(25);}
        }
    }
    internal static void UpdateReviewerDocument(JsonObject doc,string command,string? id,string? effort=null,string? name=null)
    {
        var candidate=System.Text.Json.JsonSerializer.Deserialize<Settings>(doc,Json.Options)??throw new InvalidDataException("Invalid configuration");
        candidate.ValidateReviewerSettings();
        var trimmedId=id?.Trim();
        var trimmedName=string.IsNullOrWhiteSpace(name)?null:name.Trim();
        if(command=="set-model")candidate.SetReviewerSelection(new(trimmedId??"",effort?.Trim()??""));
        else if(command=="add-model")
        {
            candidate.CustomModels.Add(new(trimmedId??"",trimmedName));
        }
        else if(command=="remove-model")
        {
            if(candidate.CustomModels.RemoveAll(m=>m.Id==trimmedId)==0)throw new InvalidDataException("Custom model not found (built-in models cannot be removed)");
            if(candidate.Model==trimmedId)candidate.SetReviewerSelection(Settings.DefaultReviewerSelection);
        }
        else throw new InvalidDataException("Unknown reviewer command");
        candidate.ValidateReviewerSettings();
        doc["model"]=candidate.Model;doc["effort"]=candidate.Effort;doc["reviewerSettingsVersion"]=1;
        doc["customModels"]=System.Text.Json.JsonSerializer.SerializeToNode(candidate.CustomModels,Json.Options);
    }
    internal static void UpdateRoutingPolicyDocument(JsonObject doc, string command, string? pattern = null, bool? enabled = null)
    {
        var candidate = System.Text.Json.JsonSerializer.Deserialize<Settings>(doc, Json.Options) ?? throw new InvalidDataException("Invalid configuration");
        candidate.ValidateMcpSettings();
        if (command == "set-mcp-bypass")
        {
            candidate.BypassMcpReview = enabled ?? throw new InvalidDataException("Missing --enabled <true|false>");
            doc["bypassMcpReview"] = candidate.BypassMcpReview;
        }
        else if (command == "add-mcp-allow")
        {
            var trimmed = pattern?.Trim();
            if (!Settings.IsValidMcpPattern(trimmed))
                throw new InvalidDataException("Invalid MCP allowlist pattern (use 1–128 ASCII letters, digits, - _ . : / * ? with a non-wildcard scope; use bypassMcpReview to skip review for all MCP tools)");
            var list = candidate.McpAllowlist.ToList();
            if (list.Any(existing => string.Equals(existing, trimmed, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Duplicate MCP allowlist pattern: " + trimmed);
            list.Add(trimmed!);
            candidate.McpAllowlist = list.ToArray();
            candidate.ValidateMcpSettings();
            doc["mcpAllowlist"] = System.Text.Json.JsonSerializer.SerializeToNode(candidate.McpAllowlist, Json.Options);
        }
        else if (command == "remove-mcp-allow")
        {
            var trimmed = pattern?.Trim();
            var list = candidate.McpAllowlist.ToList();
            if (string.IsNullOrWhiteSpace(trimmed) || list.RemoveAll(existing => string.Equals(existing, trimmed, StringComparison.OrdinalIgnoreCase)) == 0)
                throw new InvalidDataException("MCP allowlist pattern not found");
            candidate.McpAllowlist = list.ToArray();
            candidate.ValidateMcpSettings();
            doc["mcpAllowlist"] = System.Text.Json.JsonSerializer.SerializeToNode(candidate.McpAllowlist, Json.Options);
        }
        else if (command == "set-workspace-write-delegation")
        {
            candidate.DelegateWorkspaceWrites = enabled ?? throw new InvalidDataException("Missing --enabled <true|false>");
            doc["delegateWorkspaceWrites"] = candidate.DelegateWorkspaceWrites;
        }
        else if (command == "set-sandboxed-command-delegation")
        {
            candidate.DelegateSandboxedCommands = enabled ?? throw new InvalidDataException("Missing --enabled <true|false>");
            doc["delegateSandboxedCommands"] = candidate.DelegateSandboxedCommands;
        }
        else if (command == "set-web-search-delegation")
        {
            candidate.DelegateWebSearch = enabled ?? throw new InvalidDataException("Missing --enabled <true|false>");
            doc["delegateWebSearch"] = candidate.DelegateWebSearch;
        }
        else throw new InvalidDataException("Unknown routing policy command");
    }
    private static object SetRoutingPolicyLive(Settings settings, string? configPath)
    {
        if (configPath == null) throw new InvalidDataException("Missing service config path");
        var candidate = Settings.Load(configPath);
        settings.BypassMcpReview = candidate.BypassMcpReview;
        settings.McpAllowlist = candidate.McpAllowlist;
        settings.DelegateWorkspaceWrites = candidate.DelegateWorkspaceWrites;
        settings.DelegateSandboxedCommands = candidate.DelegateSandboxedCommands;
        settings.DelegateWebSearch = candidate.DelegateWebSearch;
        return new { ok = true, bypassMcpReview = settings.BypassMcpReview, mcpAllowlist = settings.McpAllowlist,
            delegateWorkspaceWrites = settings.DelegateWorkspaceWrites,
            delegateSandboxedCommands = settings.DelegateSandboxedCommands,
            delegateWebSearch = settings.DelegateWebSearch };
    }
    private static object SetReviewerLive(Settings settings,string? configPath)
    {
        if(configPath==null)throw new InvalidDataException("Missing service config path");
        var candidate=Settings.Load(configPath);
        settings.CustomModels=candidate.CustomModels;
        settings.SetReviewerSelection(candidate.Selection);
        settings.ReviewerSettingsVersion=1;
        return new{ok=true,model=candidate.Model,effort=candidate.Effort};
    }
    private static LocalDateRange? StatsDateRange(string[] args)
    {
        const string format = "yyyy-MM-dd";
        if (!args.Contains("--from-date") && !args.Contains("--to-date")) return null;
        if (!DateOnly.TryParseExact(Option(args, "--from-date"), format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) ||
            !DateOnly.TryParseExact(Option(args, "--to-date"), format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var end))
            throw new InvalidDataException("Supply both --from-date and --to-date in yyyy-MM-dd format.");
        return new LocalDateRange(start, end);
    }
    private static object SetLoggingLive(Settings settings, JsonNode? message)
    {
        if (message?["enabled"] is not JsonValue val || !val.TryGetValue<bool>(out var enabled))
            throw new InvalidDataException("Missing enabled flag");
        settings.EnableDetailedLogs = enabled;
        return new { ok = true, detailedLogs = settings.DetailedLogsActive };
    }
    private static object SetDestructiveFuseLive(Settings settings, JsonNode? message)
    {
        if (message?["enabled"] is not JsonValue val || !val.TryGetValue<bool>(out var enabled))
            throw new InvalidDataException("Missing enabled flag");
        settings.EnableDestructiveCommandFuse = enabled;
        return new { ok = true, enableDestructiveCommandFuse = settings.EnableDestructiveCommandFuse };
    }
    internal static async Task PublishReviewAsync(Settings settings, GateResponse response, Func<GateResponse, Task> write)
    {
        GateResponse final;
        Task publication;
        lock (settings.PublicationLock)
        {
            final = ReviewGate.ApplyUnattendedMode(settings.UnattendedMode, response);
            settings.PendingReviewPublications.RemoveAll(t => t.IsCompleted);
            // Encode and start the write atomically with the final mode check.
            // A setting acknowledgement drains any older writes outside the lock.
            publication = write(final);
            settings.PendingReviewPublications.Add(publication);
        }
        if (!ReferenceEquals(final, response)) await ReviewGate.AuditUnattendedOverrideAsync(settings, final);
        await publication;
    }

    internal static async Task<object> SetUnattendedModeLiveAsync(Settings settings, JsonNode? message)
    {
        if (message?["enabled"] is not JsonValue val || !val.TryGetValue<bool>(out var enabled))
            throw new InvalidDataException("Missing enabled flag");
        Task[] publications;
        lock (settings.PublicationLock)
        {
            settings.UnattendedMode = enabled;
            publications = settings.PendingReviewPublications.ToArray();
        }
        // No stale handoff write can complete after this acknowledgement. New
        // publications already see the updated mode. Never hold a lock over await.
        try { await Task.WhenAll(publications); }
        catch (Exception e) when (e is IOException or OperationCanceledException) { }
        return new { ok = true, unattendedMode = enabled };
    }
    private static object SetProtectedDelegationLive(Settings settings, JsonNode? message, string? configPath)
    {
        if (message?["enabled"] is not JsonValue val || !val.TryGetValue<bool>(out var enabled))
            throw new InvalidDataException("Missing enabled flag");
        settings.DelegateProtectedPaths = enabled;
        ProtectedPathDelegation.TrySync(settings, hostActive: true, configPath);
        return new { ok = true, delegateProtectedPaths = settings.DelegateProtectedPaths,
            activeProtectedGrants = ProtectedPathDelegation.ReadOwnedGrants(settings.DataDirectory).OrderBy(x => x, StringComparer.Ordinal).ToArray() };
    }
    private static object SetHostTakeoverLive(Settings settings, JsonNode? message, string? configPath)
    {
        var host = Json.Text(message, "host")?.Trim().ToLowerInvariant();
        if (host is not ("antigravity" or "orca"))
            throw new InvalidDataException("Invalid host value");
        if (message?["enabled"] is not JsonValue val || !val.TryGetValue<bool>(out var enabled))
            throw new InvalidDataException("Missing enabled flag");
        if (host == "orca") settings.TakeoverOrca = enabled;
        else settings.TakeoverAntigravity = enabled;
        ProtectedPathDelegation.TrySync(settings, hostActive: true, configPath);
        return new { ok = true, host, takeoverAntigravity = settings.TakeoverAntigravity, takeoverOrca = settings.TakeoverOrca };
    }
    private static string ResolveDataDir(string[] args, string config)
    {
        var portable = StorageLayout.FromConfig(config);
        if (portable != null) return portable.DataDirectory;
        var explicitDir = Option(args, "--data-dir");
        if (!string.IsNullOrWhiteSpace(explicitDir)) return Path.GetFullPath(explicitDir);
        if (File.Exists(config))
        {
            try
            {
                var dir = Json.Text(JsonNode.Parse(File.ReadAllText(config)), "dataDirectory");
                if (!string.IsNullOrWhiteSpace(dir)) return Path.GetFullPath(dir);
            }
            catch { }
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "gravity-guardian-data");
    }
    private static string? ResolvePricingPath(string[] args, string config)
    {
        var explicitPath = Option(args, "--pricing");
        if (!string.IsNullOrWhiteSpace(explicitPath)) return Path.GetFullPath(explicitPath);
        var configDir = Path.GetDirectoryName(Path.GetFullPath(config));
        if (!string.IsNullOrEmpty(configDir))
        {
            var candidate = Path.Combine(configDir, "pricing.json");
            if (File.Exists(candidate)) return candidate;
        }
        var portable = StorageLayout.FromConfig(config);
        if (portable != null) return Path.Combine(portable.ProgramDirectory, "pricing.json");
        return ResolvePricingPathFromMessage(null);
    }
    private static string? ResolvePricingPathFromMessage(string? requested)
    {
        if (!string.IsNullOrWhiteSpace(requested) && File.Exists(requested)) return Path.GetFullPath(requested);
        var baseSibling = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "pricing.json"));
        return File.Exists(baseSibling) ? baseSibling : null;
    }
    private static string? ToolIdentity(JsonNode? payload)=>payload?["toolCall"] is JsonObject call?
        Json.Hash(ReviewAdapter.Canonical(NativeTranscript.NormalizeToolCall(call))):null;
    private static object Capabilities(Settings settings,string policyHash)
    {
        var selection=settings.Selection;
        return new{status="running",version=typeof(Program).Assembly.GetName().Version!.ToString(3),nativeRouting=settings.EnableNativeRouting,
        storageMode=settings.PortableRoot==null?"installed":"portable",portableRoot=settings.PortableRoot,
        ruleVersion=ReviewRoute.Version,inputVersion=ReviewAdapter.InputVersion,adapterVersion=ReviewAdapter.Version,adapterInstructionHash=ReviewAdapter.Hash,transportVersion=ReviewAdapter.TransportVersion,
        policyHash,
        guardVersion=DenialGuard.Version,guardScope="bound_request",guardStateDirectory=Path.Combine(settings.DataDirectory,"denial-guard"),guardState=DenialGuard.Diagnostics(settings),
        nativeTurnIdAvailable=false,nativeInterruptionAvailable=false,runtimeEffectiveScopeComplete=false,model=selection.Model,effort=selection.Effort,
        presetModels=Settings.PresetModels,customModels=settings.CustomModels,
        reviewerBackend="NativeGuardian",nativeState=settings.EnableNativeState,escalateAuthorizedDenials=settings.EscalateAuthorizedDenials,
        delegateProtectedPaths=settings.DelegateProtectedPaths,
        bypassMcpReview=settings.BypassMcpReview,
        mcpAllowlist=settings.McpAllowlist,
        delegateWorkspaceWrites=settings.DelegateWorkspaceWrites,
        delegateSandboxedCommands=settings.DelegateSandboxedCommands,
        delegateWebSearch=settings.DelegateWebSearch,
        enableDestructiveCommandFuse=settings.EnableDestructiveCommandFuse,
        unattendedMode=settings.UnattendedMode,
        takeoverAntigravity=settings.TakeoverAntigravity,
        takeoverOrca=settings.TakeoverOrca,
        activeProtectedGrants=ProtectedPathDelegation.ReadOwnedGrants(settings.DataDirectory).OrderBy(x=>x,StringComparer.Ordinal).ToArray(),
        guardianProtocol=GuardianFacts.Protocol,
        nativeBridgePolicyHash=Json.Hash(GuardianFacts.BridgePolicy),
        inferenceDispatchCap=(int?)null,maxAttempts=GuardianFacts.MaxReviewAttempts,
        detailedLogs=settings.DetailedLogsActive,maxLogSegmentBytes=settings.MaxLogSegmentBytes,
        adapter="native-guardian",pid=Environment.ProcessId};
    }
}
