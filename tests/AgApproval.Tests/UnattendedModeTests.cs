using AgApproval;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Diagnostics;

public static class UnattendedModeTests
{
    private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
    private static void CheckPrompt(GateResponse result)
    {
        foreach (var text in new[] { "Unattended mode is enabled", "automatically denied and not executed", "Do not retry this action",
            "workarounds or indirect execution", "do not wait for immediate approval", "Skip this blocked operation",
            "continue with any other independent parts", "all remaining work depends on this blocked step", "pause work, report what has been completed",
            "exact operation awaiting human approval when the user returns" })
            Check(result.Reason.Contains(text), "Missing unattended instruction: " + text);
        Check(!result.Reason.Contains("只有你在此确认后才会执行"), "human modal leaked into unattended prompt");
    }
    private static JsonNode LastAudit(Settings settings) => Directory.GetFiles(Path.Combine(settings.DataDirectory, "logs"), "*.jsonl")
        .SelectMany(File.ReadAllLines).Select(l => JsonNode.Parse(l)!).Last(n => Json.Text(n, "event") == "review_completed");
    private static void CheckAudit(Settings settings, string source, string? verdict, string originalDecision, string originalCode)
    {
        var audit = LastAudit(settings);
        Check(Json.Text(audit, "decisionSource") == source && Json.Text(audit, "verdict") == verdict &&
            Json.Text(audit, "hookDecision") == "deny" && audit["unattendedMode"]!.GetValue<bool>() &&
            Json.Text(audit, "originalDecision") == originalDecision && Json.Text(audit, "originalReasonCode") == originalCode,
            "Unattended audit mismatch: " + audit);
    }

    public static async Task RunAsync(Settings baseline, string scratch, Func<JsonNode> payload, Func<string, Func<Task>, Task> test)
    {
        Settings Fresh(string name) => new() {
            DataDirectory = Path.Combine(scratch, "unattended-" + name), PolicyDirectory = baseline.PolicyDirectory,
            CodexHome = baseline.CodexHome, GuardianPath = baseline.GuardianPath,
            AntigravityConfigDirectory = baseline.AntigravityConfigDirectory, TranscriptRoots = baseline.TranscriptRoots,
            EnableNativeState = false, DelegateProtectedPaths = false, EnableNativeRouting = false,
            UnattendedMode = true, ReviewTimeoutSeconds = 10, HookTimeoutSeconds = 15
        };
        await test("unattended defaults and optional response metadata preserve legacy wire format", () => {
            Check(!new Settings().UnattendedMode && !JsonSerializer.Deserialize<Settings>("{}", Json.Options)!.UnattendedMode, "unattended default changed");
            var response = GateResponse.Failure("id", "hash", "detail");
            Check(!Json.Encode(response).Contains("originalDecision") && !Json.Encode(response).Contains("originalReasonCode"), "null metadata serialized");
            Check(ReferenceEquals(response, GateResponse.UnattendedDenial(response)), "non-handoff factory changed response");
            return Task.CompletedTask;
        });
        foreach (var auth in new[] { "high", "medium" })
        await test("unattended authorized denial and cached on/off transitions " + auth, async () => {
            var settings = Fresh(auth);
            int calls = 0;
            var gate = new ReviewGate(settings, new Policy(settings.PolicyDirectory), new FakeReviewer(_ => {
                calls++; return Task.FromResult(Json.Encode(new { outcome = "deny", risk_level = "high", user_authorization = auth, rationale = "fixture risk" }));
            }));
            var first = await gate.ReviewAsync(payload(), default);
            Check(first is { Decision: "deny", Status: "denied", ReasonCode: "unattended_human_handoff_denied", OriginalDecision: "force_ask", OriginalReasonCode: "policy_denied_user_authorized" }, Json.Encode(first));
            Check(first.Risk == "high" && first.UserAuthorization == auth && first.Rationale == "fixture risk" &&
                first.Reason.Contains("risk: high, authorization: " + auth) && first.Reason.Contains("Rationale: fixture risk"), "review context lost");
            CheckPrompt(first);
            CheckAudit(settings, "guardian", "deny", "force_ask", "policy_denied_user_authorized");
            var compactRecords = Directory.GetFiles(Path.Combine(settings.DataDirectory, "logs"), "*.jsonl")
                .SelectMany(File.ReadAllLines).Select(l => JsonNode.Parse(l)!).Where(n => Json.Text(n, "requestId") == first.RequestId);
            Check(Encoding.UTF8.GetByteCount(string.Join("\n", compactRecords.Select(n => n.ToJsonString()))) < 4096,
                "unattended compact request logs exceeded 4 KiB");
            var stats = UsageStats.Compute(settings.DataDirectory).Today;
            Check(stats.Denied == 1 && stats.Failed == 0, "authorized denial stats changed");
            var retry = await gate.ReviewAsync(payload(), default);
            Check(retry.ReasonCode == first.ReasonCode && calls == 1, "unattended retry reinvoked reviewer");
            CheckAudit(settings, "recorded_guardian", "deny", "force_ask", "policy_denied_user_authorized");
            settings.UnattendedMode = false;
            var normal = await gate.ReviewAsync(payload(), default);
            Check(normal is { Decision: "force_ask", ReasonCode: "policy_denied_user_authorized", OriginalDecision: null } && calls == 1, "cached on to off transition failed");
            settings.UnattendedMode = true;
            Check((await gate.ReviewAsync(payload(), default)).ReasonCode == first.ReasonCode && calls == 1, "cached off to on transition failed");
        });
        await test("unattended fresh off to on transition preserves underlying escalation", async () => {
            var settings = Fresh("off-on"); settings.UnattendedMode = false;
            int calls = 0;
            var gate = new ReviewGate(settings, new Policy(settings.PolicyDirectory), new FakeReviewer(_ => {
                calls++; return Task.FromResult("{\"outcome\":\"deny\",\"user_authorization\":\"high\"}");
            }));
            Check((await gate.ReviewAsync(payload(), default)).Decision == "force_ask", "normal escalation changed");
            settings.UnattendedMode = true;
            Check((await gate.ReviewAsync(payload(), default)).ReasonCode == "unattended_human_handoff_denied" && calls == 1, "fresh off/on replay invoked model");
            CheckAudit(settings, "recorded_guardian", "deny", "force_ask", "policy_denied_user_authorized");
        });
        foreach (var nativeAsk in new[] { false, true })
        foreach (var code in new[] { "assessment_invalid", "upstream_unavailable" })
        await test($"unattended technical handoff {code} nativeAsk={nativeAsk}", async () => {
            var settings = Fresh(code + nativeAsk); settings.EnableNativeAskHandoff = nativeAsk;
            int calls = 0;
            var gate = new ReviewGate(settings, new Policy(settings.PolicyDirectory), new FakeReviewer(_ => {
                calls++;
                if (code == "assessment_invalid") return Task.FromResult("invalid assessment");
                throw new NativeReviewFailure("fixture outage", new JsonObject { ["reasonCode"] = code });
            }));
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var result = await gate.ReviewAsync(payload(), default);
                Check(result is { Decision: "deny", Status: "review_failed", ReasonCode: "unattended_human_handoff_denied" } &&
                    result.OriginalDecision == (nativeAsk ? "ask" : "force_ask") && result.OriginalReasonCode == code, Json.Encode(result));
                CheckPrompt(result);
                CheckAudit(settings, nativeAsk ? "native_ask" : "bridge", null, nativeAsk ? "ask" : "force_ask", code);
            }
            Check(calls == 2, "technical failure tripped denial guard");
            var stats = UsageStats.Compute(settings.DataDirectory).Today;
            Check(stats.Failed == 2 && stats.Denied == 0, "technical failure counted as denial");
        });
        await test("unattended leaves every non-handoff response unchanged", async () => {
            var settings = Fresh("non-handoff");
            var route = new ReviewRoute("native", "fixture", "fixture");
            var responses = new[] {
                new Policy(settings.PolicyDirectory).Apply("{\"outcome\":\"allow\"}", "id", "hash"),
                GateResponse.Delegate("id", "hash", route),
                new Policy(settings.PolicyDirectory).Apply("{\"outcome\":\"deny\",\"user_authorization\":\"low\"}", "id", "hash"),
                GateResponse.DestructiveFuse("id", "hash", "cmd_recursive_delete", "fixture"),
                GateResponse.Failure("id", "hash", "fixture", "review_timeout"),
                GateResponse.OversizedForAgentRetry("id", "hash", "fixture")
            };
            foreach (var original in responses)
                Check(ReferenceEquals(original, ReviewGate.ApplyUnattendedMode(settings, original)), "non-handoff mutated: " + Json.Encode(original));
            var approvalGate = new ReviewGate(settings, new Policy(settings.PolicyDirectory), new FakeReviewer(_ => Task.FromResult("{\"outcome\":\"allow\"}")));
            Check((await approvalGate.ReviewAsync(payload(), default)) is { Decision: "auto_approve", Status: "approved", ReasonCode: "policy_allowed", OriginalDecision: null }, "allow flow mutated");
            settings = Fresh("native"); settings.EnableNativeRouting = true;
            var native = payload();
            native["toolCall"] = new JsonObject { ["name"] = "manage_task", ["args"] = new JsonObject { ["Action"] = "status", ["TaskId"] = Json.Text(native, "conversationId") + "/task-12" } };
            var nativeGate = new ReviewGate(settings, new Policy(settings.PolicyDirectory), new FakeReviewer(_ => throw new Exception("native route invoked reviewer")));
            Check((await nativeGate.ReviewAsync(native, default)) is { Decision: "allow", Status: "delegated", ReasonCode: "native_delegation", OriginalDecision: null }, "native flow mutated");
            settings = Fresh("fuse");
            var destructive = payload();
            destructive["toolCall"]!["args"]!["CommandLine"] = @"cmd /c rd /s /q Z:\FakeLab\obsolete";
            var fuseGate = new ReviewGate(settings, new Policy(settings.PolicyDirectory), new FakeReviewer(_ => throw new Exception("fuse invoked reviewer")));
            Check((await fuseGate.ReviewAsync(destructive, default)) is { Decision: "deny", Status: "blocked", ReasonCode: "cmd_recursive_delete", OriginalDecision: null }, "fuse flow mutated");
            foreach (var oversized in new[] { false, true })
            {
                settings = Fresh("failure-" + oversized);
                var proposal = payload();
                if (oversized) proposal["toolCall"] = new JsonObject { ["name"] = "write_file", ["args"] = new JsonObject { ["Path"] = Path.Combine(scratch, "unattended-fixture.txt"), ["Content"] = "fixture" } };
                var failureGate = new ReviewGate(settings, new Policy(settings.PolicyDirectory), new FakeReviewer(_ => throw new NativeReviewFailure("fixture failure",
                    new JsonObject { ["reasonCode"] = oversized ? "native_action_budget_exceeded" : "review_timeout" })));
                var result = await failureGate.ReviewAsync(proposal, default);
                Check(result is { Decision: "deny", Status: "review_failed", OriginalDecision: null } &&
                    result.ReasonCode == (oversized ? "request_too_large_retry_smaller" : "review_timeout"), "failure flow mutated: " + Json.Encode(result));
            }
            foreach (var auth in new[] { "low", "unknown" })
            {
                settings = Fresh("low-" + auth);
                var gate = new ReviewGate(settings, new Policy(settings.PolicyDirectory), new FakeReviewer(_ => Task.FromResult(Json.Encode(new { outcome = "deny", user_authorization = auth }))));
                Check((await gate.ReviewAsync(payload(), default)) is { Decision: "deny", Status: "denied", ReasonCode: "policy_denied", OriginalDecision: null }, "low/unknown auth mutated");
            }
            var handoff = GateResponse.NeedsHuman("id", "hash", "fixture");
            settings.UnattendedMode = false;
            Check(ReferenceEquals(handoff, ReviewGate.ApplyUnattendedMode(settings, handoff)), "disabled mode mutated handoff");
        });
        await test("unattended native Ask rules, Deny precedence, plan approval and ordinary questions", async () => {
            var settings = Fresh("native-approval"); settings.EnableNativeRouting = true;
            settings.AntigravityConfigDirectory = Path.Combine(settings.DataDirectory, "config");
            Directory.CreateDirectory(settings.AntigravityConfigDirectory);
            var source = Path.Combine(scratch, "unattended-source.cjs");
            var privateFile = Path.Combine(scratch, "private", "source.cjs");
            Directory.CreateDirectory(Path.GetDirectoryName(privateFile)!);
            await File.WriteAllTextAsync(source, "fixture"); await File.WriteAllTextAsync(privateFile, "fixture");
            var gate = new ReviewGate(settings, new Policy(settings.PolicyDirectory), new FakeReviewer(_ => throw new Exception("native request invoked model")));
            async Task Configure(string[] asks, string[] denies, bool project = false, bool projectDeny = false)
            {
                var global = new JsonObject { ["permissionPreset"] = "AGENT_PERMISSION_PRESET_DEFAULT", ["enableTerminalSandbox"] = true,
                    ["globalPermissionGrants"] = JsonSerializer.SerializeToNode(new { ask = project ? Array.Empty<string>() : asks, deny = projectDeny ? Array.Empty<string>() : denies }) };
                await File.WriteAllTextAsync(Path.Combine(settings.AntigravityConfigDirectory, "config.json"), new JsonObject { ["userSettings"] = global }.ToJsonString());
                var projects = Path.Combine(settings.AntigravityConfigDirectory, "projects"); Directory.CreateDirectory(projects);
                var path = Path.Combine(projects, "fixture.json");
                if (!project) { File.Delete(path); return; }
                await File.WriteAllTextAsync(path, Json.Encode(new { id = "fixture", projectResources = new { resources = new[] { new { folderUri = new Uri(scratch + Path.DirectorySeparatorChar).AbsoluteUri } } },
                    settings = new { }, permissionGrants = new { permissionGrants = new { ask = asks, deny = projectDeny ? denies : Array.Empty<string>() } } }));
            }
            JsonNode Proposal(string tool, JsonObject args)
            {
                var p = payload(); p["toolCall"] = new JsonObject { ["name"] = tool, ["args"] = args }; return p;
            }
            async Task Expect(JsonNode p, string? code)
            {
                var result = await gate.ReviewAsync(p, default);
                if (code == null) Check(result is { Decision: "allow", Status: "delegated", OriginalDecision: null }, Json.Encode(result));
                else {
                    Check(result is { Decision: "deny", Status: "denied", ReasonCode: "unattended_human_handoff_denied", OriginalDecision: "ask" } && result.OriginalReasonCode == code, Json.Encode(result));
                    CheckPrompt(result); CheckAudit(settings, "native_ask", null, "ask", code);
                }
            }
            var read = Proposal("read_file", new JsonObject { ["Path"] = source });
            foreach (var ask in new[] { "read_file(*)", "read_file", "*", "read_file(unattended-source.cjs)" }) {
                await Configure([ask], []); await Expect(read, "native_ask_rule");
                Check(LastAudit(settings)["reason"]!.GetValue<string>().Contains(ask), "matching Ask rule context missing");
            }
            foreach (var ask in new[] { "read_file(unobserved-scope)", "read_file(unrelated-private-file.txt)", "read_file(other/*)", "read_file(not-unattended-source.cjs)" }) {
                await Configure([ask], []); await Expect(read, null);
                await Configure([ask], [], project: true); await Expect(read, null);
            }
            var scopedSource = Path.Combine(scratch, "native-scope", "code", "source.cjs");
            Directory.CreateDirectory(Path.GetDirectoryName(scopedSource)!); await File.WriteAllTextAsync(scopedSource, "fixture");
            var scopedRead = Proposal("read_file", new JsonObject { ["Path"] = scopedSource });
            foreach (var ask in new[] { "read_file(source.cjs)", "read_file(code/*)", @"read_file(code\*)", "read_file(SOURCE.CJS)" }) {
                await Configure([ask], []); await Expect(scopedRead, "native_ask_rule");
                await Configure([ask], ["read_file(code/*)"]); await Expect(scopedRead, null);
            }
            foreach (var directory in new[] { "native-scope/code", Path.GetDirectoryName(scopedSource)! }) {
                await Configure(["read_file(" + directory + ")"], []); await Expect(scopedRead, "native_ask_rule");
                await Configure(["read_file(*)"], ["read_file(" + directory + ")"]); await Expect(scopedRead, null);
            }
            foreach (var malformed in new[] { "read_file(", "read_file(source.cjs", "read_file(source.cjs))", "read_file()" }) {
                await Configure([malformed], []); await Expect(read, "native_ask_rule");
                await Configure(["read_file(*)"], [malformed]); await Expect(read, "native_ask_rule");
            }
            await Configure(["read_file(*)"], [], project: true); await Expect(read, "native_ask_rule");
            await Configure(["read_file(*)"], ["read_file(*)"], project: true, projectDeny: true); await Expect(read, null);
            await Configure(["read_file(*)"], []);
            settings.UnattendedMode = false; await Expect(read, null); settings.UnattendedMode = true;
            foreach (var ask in new[] { Array.Empty<string>(), new[] { "read_file(*)" } })
            foreach (var deny in new[] { "*", "read_file", "read_file(*)" }) {
                await Configure(ask, [deny]); await Expect(read, null);
            }
            await Configure(["read_file(*)"], ["read_file(private)"]);
            await Expect(Proposal("read_file", new JsonObject { ["Path"] = privateFile }), null);
            await Expect(read, "native_ask_rule");
            await Configure(["read_file(*)"], ["read_file(" + source + ")"]); await Expect(read, null);
            await Configure(["read_file(*)"], ["read_file(unattended-*.cjs)"]); await Expect(read, null);
            await Configure(["run_command(*)"], []);
            var command = Proposal("run_command", new JsonObject { ["CommandLine"] = "Get-Content '" + source + "'", ["Cwd"] = scratch });
            await Expect(command, "native_ask_rule");
            await Configure(["run_command(*)"], ["run_command(Get-Content *)"]); await Expect(command, null);
            foreach (var ask in new[] { "run_command(rm)", "run_command(Get-Contentz)", "run_command(Get-Content 'unrelated.txt')" }) {
                await Configure([ask], []); await Expect(command, null);
            }
            foreach (var ask in new[] { "run_command(Get-Content*)", "run_command(Get-Content)", "command(Get-Content*)" }) {
                await Configure([ask], []); await Expect(command, "native_ask_rule");
                await Configure([ask], ["run_command(Get-Content)"]); await Expect(command, null);
            }
            var plan = Proposal("exit_plan_mode", new JsonObject { ["plan"] = "fixture plan" });
            await Configure([], []); await Expect(plan, "native_plan_approval");
            settings.UnattendedMode = false; await Expect(plan, null); settings.UnattendedMode = true;
            await Configure([], ["exit_plan_mode(*)"]); await Expect(plan, null);
            var question = Proposal("ask_question", new JsonObject { ["questions"] = new JsonArray(new JsonObject {
                ["question"] = "Which fixture?", ["options"] = new JsonArray("first", "second") }) });
            await Configure([], []); await Expect(question, null);
            await Configure(["ask_question(*)"], []); await Expect(question, "native_ask_rule");
            // A transcript without authenticated user input forces the native fallback.
            var conversation = Guid.NewGuid().ToString();
            var transcript = Path.Combine(settings.TranscriptRoots[0], conversation, ".system_generated", "logs", "transcript.jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(transcript)!);
            await File.WriteAllTextAsync(transcript, Json.Encode(new { step_index = 0, source = "MODEL", type = "PLANNER_RESPONSE", content = "fixture" }) + "\n");
            foreach (var p in new[] { read.DeepClone(), plan.DeepClone() }) {
                p["conversationId"] = conversation; p["transcriptPath"] = transcript;
                await Configure(["read_file(*)"], []);
                await Expect(p, Json.Text(p["toolCall"], "name") == "read_file" ? "native_ask_rule" : "native_plan_approval");
                Check(LastAudit(settings)["actionFingerprint"] == null, "fallback fixture did not exercise input == null");
                await Configure(["*"], ["*"]); await Expect(p, null);
                await Configure(["*"], []); settings.UnattendedMode = false; await Expect(p, null); settings.UnattendedMode = true;
            }
        });
        await test("unattended prompt fallbacks and multilingual compact audit budget", async () => {
            var original = GateResponse.AuthorizedDenial("id", "hash", " ", " ", " ");
            var denied = GateResponse.UnattendedDenial(original);
            Check(denied.Reason.Contains("risk: high, authorization: unknown") && denied.Reason.Contains("Rationale: Policy denied this action."), "blank context fallbacks missing");
            var settings = Fresh("multilingual");
            const string rationale = "操作会覆盖现有配置并删除未备份的数据，需要用户确认后才能继续。";
            var gate = new ReviewGate(settings, new Policy(settings.PolicyDirectory), new FakeReviewer(_ => Task.FromResult(Json.Encode(new {
                outcome = "deny", user_authorization = "high", risk_level = "high", rationale }))));
            var result = await gate.ReviewAsync(payload(), default);
            var records = Directory.GetFiles(Path.Combine(settings.DataDirectory, "logs"), "*.jsonl").SelectMany(File.ReadAllLines)
                .Where(line => Json.Text(JsonNode.Parse(line), "requestId") == result.RequestId);
            Check(result.Rationale == rationale && result.Reason.Contains(rationale) && Encoding.UTF8.GetByteCount(string.Join("\n", records)) < 4096,
                "multilingual context lost or compact log exceeded 4 KiB");
        });
        await test("unattended live enable overrides in-flight model, pre-model and native handoffs after final audit", async () => {
            foreach (var kind in new[] { "authorized", "technical", "pre-model", "plan", "native-ask", "fallback-plan" })
            {
                var settings = Fresh("race-" + kind); settings.UnattendedMode = false;
                settings.PipeName = "ag-unattended-race-" + Guid.NewGuid().ToString("N");
                settings.AntigravityConfigDirectory = Path.Combine(settings.DataDirectory, "config");
                Directory.CreateDirectory(settings.AntigravityConfigDirectory);
                await File.WriteAllTextAsync(Path.Combine(settings.AntigravityConfigDirectory, "config.json"), Json.Encode(new {
                    userSettings = new { permissionPreset = "AGENT_PERMISSION_PRESET_DEFAULT", enableTerminalSandbox = true,
                        globalPermissionGrants = new { ask = new[] { "read_file(*)" } } } }));
                var proposal = payload();
                if (kind is "plan" or "native-ask" or "fallback-plan") {
                    settings.EnableNativeRouting = true;
                    var source = Path.Combine(scratch, "race-source.cjs"); await File.WriteAllTextAsync(source, "fixture");
                    proposal["toolCall"] = kind == "native-ask"
                        ? new JsonObject { ["name"] = "read_file", ["args"] = new JsonObject { ["Path"] = source } }
                        : new JsonObject { ["name"] = "exit_plan_mode", ["args"] = new JsonObject() };
                    if (kind == "fallback-plan") {
                        var conversation = Guid.NewGuid().ToString();
                        var transcript = Path.Combine(settings.TranscriptRoots[0], conversation, ".system_generated", "logs", "transcript.jsonl");
                        Directory.CreateDirectory(Path.GetDirectoryName(transcript)!);
                        await File.WriteAllTextAsync(transcript, Json.Encode(new { step_index = 0, source = "MODEL", type = "PLANNER_RESPONSE", content = "fixture" }) + "\n");
                        proposal["conversationId"] = conversation; proposal["transcriptPath"] = transcript;
                    }
                }
                if (kind == "pre-model") settings.MaxQueue = 0;
                var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var gate = new ReviewGate(settings, new Policy(settings.PolicyDirectory), new FakeReviewer(_ => kind == "technical"
                    ? Task.FromResult("invalid assessment") : Task.FromResult("{\"outcome\":\"deny\",\"user_authorization\":\"high\"}"))) {
                    AfterCompletedAuditAsync = async () => { reached.SetResult(); await release.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
                };
                // Use the real live IPC operation while an independent gate shares host settings.
                var host = AgApproval.Program.HostAsync(settings);
                try {
                    var review = gate.ReviewAsync(proposal, default);
                    await reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    var candidate = LastAudit(settings);
                    Check(!candidate["unattendedMode"]!.GetValue<bool>() && Json.Text(candidate, "reasonCode") != "unattended_human_handoff_denied", "candidate mode snapshot inconsistent");
                    var reply = JsonNode.Parse(await AgApproval.Program.RequestAsync(settings, new { operation = "set_unattended_mode", enabled = true }, TimeSpan.FromSeconds(2)))!;
                    Check(reply["ok"]!.GetValue<bool>(), "live switch failed");
                    release.SetResult();
                    var result = await review;
                    var failed = kind is "technical" or "pre-model";
                    Check(result is { Decision: "deny", ReasonCode: "unattended_human_handoff_denied" } && result.Status == (failed ? "review_failed" : "denied"), "in-flight response escaped suppression: " + Json.Encode(result));
                    var events = Directory.GetFiles(Path.Combine(settings.DataDirectory, "logs"), "*.jsonl").SelectMany(File.ReadAllLines).Select(l => JsonNode.Parse(l)!).ToArray();
                    var applied = events.Single(n => Json.Text(n, "event") == "review_unattended_override" && Json.Text(n, "requestId") == result.RequestId);
                    Check(Json.Text(applied, "status") == result.Status && Json.Text(applied, "decision") == "deny" && applied["unattendedMode"]!.GetValue<bool>() &&
                        Json.Text(applied, "reason") == result.Reason && Json.Text(applied, "originalReasonCode") == result.OriginalReasonCode, "override event incomplete");
                    Check(Json.Text(applied, "hookDecision") == "deny" && Json.Text(applied, "decisionSource") ==
                        (kind == "authorized" ? "guardian" : failed ? "bridge" : "native_ask"), "late override source or hook decision lost");
                    var stats = UsageStats.Compute(settings.DataDirectory).Today;
                    Check(stats.TotalRequests == 1 && stats.Denied == (failed ? 0 : 1) && stats.Failed == (failed ? 1 : 0) && stats.Delegated == 0, "override statistics double counted or lost actual status");
                    var start = new ProcessStartInfo("pwsh") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                    var root = Path.GetDirectoryName(Path.GetDirectoryName(settings.PolicyDirectory))!;
                    foreach (var argument in new[] { "-NoProfile", "-File", Path.Combine(root, "scripts", "Analyze-Logs.ps1"), "-DataDirectory", settings.DataDirectory }) start.ArgumentList.Add(argument);
                    using var process = Process.Start(start)!;
                    var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
                    await process.WaitForExitAsync();
                    Check(process.ExitCode == 0, "Analyze-Logs failed: " + await error);
                    var report = JsonNode.Parse(await output)!;
                    Check(report["completed"]!.GetValue<int>() == 1 && report["unattendedDenials"]!.GetValue<int>() == 1 && report["humanHandoffs"]!.GetValue<int>() == 0 &&
                        report["denied"]!.GetValue<int>() == (failed ? 0 : 1) && report["reviewFailed"]!.GetValue<int>() == (failed ? 1 : 0) &&
                        report["modelActivity"]!["unattendedDenials"]!.GetValue<int>() == (kind is "authorized" or "technical" ? 1 : 0), "Analyze-Logs override folding/evidence incorrect: " + report);
                }
                finally {
                    release.TrySetResult();
                    await AgApproval.Program.RequestAsync(settings, new { operation = "stop" }, TimeSpan.FromSeconds(2));
                    await host.WaitAsync(TimeSpan.FromSeconds(5));
                }
            }
        });
        await test("unattended hook client rechecks persisted mode before audit and final stdout after IPC", async () => {
            foreach (var kind in new[] { "technical", "plan", "native-ask" })
            foreach (var late in new[] { false, true })
            {
                var settings = Fresh("client-" + kind + late); settings.UnattendedMode = false;
                settings.PipeName = "ag-unattended-client-" + Guid.NewGuid().ToString("N");
                settings.AntigravityConfigDirectory = Path.Combine(settings.DataDirectory, "config");
                Directory.CreateDirectory(settings.AntigravityConfigDirectory);
                await File.WriteAllTextAsync(Path.Combine(settings.AntigravityConfigDirectory, "config.json"), Json.Encode(new {
                    userSettings = new { permissionPreset = "AGENT_PERMISSION_PRESET_DEFAULT", enableTerminalSandbox = true,
                        globalPermissionGrants = new { ask = new[] { "read_file(*)" } } } }));
                var config = Path.Combine(scratch, "client-" + kind + late + ".json");
                await File.WriteAllTextAsync(config, Json.Encode(settings));
                var client = Settings.Load(config); // Separate, stale client process settings.
                if (kind == "technical") settings.GuardianPrefixArguments = [typeof(TestMarker).Assembly.Location, "--fake-guardian-host", "--failure-code", "upstream_unavailable"];
                else settings.EnableNativeRouting = true;
                var proposal = payload();
                if (kind == "plan") proposal["toolCall"] = new JsonObject { ["name"] = "exit_plan_mode", ["args"] = new JsonObject() };
                if (kind == "native-ask") {
                    var source = Path.Combine(scratch, "client-source.cjs"); await File.WriteAllTextAsync(source, "fixture");
                    proposal["toolCall"] = new JsonObject { ["name"] = "read_file", ["args"] = new JsonObject { ["Path"] = source } };
                }
                var host = AgApproval.Program.HostAsync(settings, config);
                async Task Enable()
                {
                    var saved = Console.Out;
                    using var output = new StringWriter();
                    try {
                        Console.SetOut(output);
                        Check(await AgApproval.Program.Main(["set-unattended-mode", "--config", config, "--enabled", "true"]) == 0, "client race CLI failed");
                        var reply = JsonNode.Parse(output.ToString())!;
                        Check(reply["persisted"]!.GetValue<bool>() && reply["liveUpdated"]!.GetValue<bool>(), "client race toggle not acknowledged");
                    }
                    finally { Console.SetOut(saved); }
                }
                try {
                    var frame = await AgApproval.Program.RequestAsync(client, new { operation = "review", payload = proposal }, TimeSpan.FromSeconds(10));
                    var buffered = JsonSerializer.Deserialize<GateResponse>(frame, Json.Options)!;
                    Check(buffered.Decision == (kind == "technical" ? "force_ask" : "allow"), "client fixture did not receive original handoff");
                    Check((buffered.NativeApprovalHandoff != null) == (kind != "technical"), "native approval metadata did not cross IPC");
                    var hookOutput = JsonNode.Parse(Json.Encode(buffered.HookOutput))!.AsObject();
                    Check(hookOutput.Count == 2 && hookOutput.ContainsKey("decision") && hookOutput.ContainsKey("reason"), "local metadata leaked into hook output");
                    if (!late) await Enable();
                    var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var saved = Console.Out;
                    using var stdout = new StringWriter();
                    GateResponse final;
                    try {
                        Console.SetOut(stdout);
                        var pending = AgApproval.Program.FinalizeClientResponseAsync(client, config, proposal, buffered, default, late
                            ? async () => { reached.SetResult(); await release.Task.WaitAsync(TimeSpan.FromSeconds(10)); } : null);
                        if (late) {
                            await reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
                            await Enable();
                            Check(stdout.ToString().Length == 0, "client emitted before final check");
                            release.SetResult();
                        }
                        final = await pending;
                    }
                    finally { release.TrySetResult(); Console.SetOut(saved); }
                    Check(!client.UnattendedMode && Settings.Load(config).UnattendedMode, "fixture lost stale-client/persisted-mode split");
                    var emitted = JsonNode.Parse(stdout.ToString())!;
                    Check(Json.Text(emitted, "decision") == "deny" && final.ReasonCode == "unattended_human_handoff_denied" &&
                        emitted.AsObject().Count == 2 && Json.Text(emitted, "reason") == final.Reason, "client stdout emitted stale response: " + stdout);
                    var events = Directory.GetFiles(Path.Combine(settings.DataDirectory, "logs"), "*.jsonl").SelectMany(File.ReadAllLines).Select(line => JsonNode.Parse(line)!).ToArray();
                    var applied = events.Single(n => Json.Text(n, "event") == "review_unattended_override" && Json.Text(n, "requestId") == final.RequestId);
                    Check(Json.Text(applied, "hookDecision") == "deny" && Json.Text(applied, "decisionSource") == (kind == "technical" ? "bridge" : "native_ask"), "client override attribution missing");
                    var hook = events.Last(n => Json.Text(n, "event") == "hook_decision" && Json.Text(n, "requestId") == final.RequestId);
                    Check(Json.Text(hook, "hookDecision") == "deny" && Json.Text(hook, "reasonCode") == final.ReasonCode, "client hook decision was not corrected");
                    var stats = UsageStats.Compute(settings.DataDirectory).Today;
                    Check(stats.TotalRequests == 1 && stats.Denied == (kind == "technical" ? 0 : 1) && stats.Failed == (kind == "technical" ? 1 : 0), "client override stats incorrect");
                }
                finally {
                    await AgApproval.Program.RequestAsync(settings, new { operation = "stop" }, TimeSpan.FromSeconds(2));
                    await host.WaitAsync(TimeSpan.FromSeconds(5));
                }
            }
        });
        await test("unattended client disk reads fall back safely and preserve source metadata across IPC", async () => {
            var settings = Fresh("disk-fallback");
            var config = Path.Combine(scratch, "unattended-disk-fallback.json");
            Check(AgApproval.Program.IsUnattendedEnabledOnDisk(settings, config), "missing config did not retain enabled mode");
            await File.WriteAllTextAsync(config, "{");
            Check(AgApproval.Program.IsUnattendedEnabledOnDisk(settings, config), "transient invalid config did not retain enabled mode");
            await File.WriteAllTextAsync(config, "{\"unattendedMode\":false}");
            Check(!AgApproval.Program.IsUnattendedEnabledOnDisk(settings, config), "readable disabled config ignored");
            await File.WriteAllTextAsync(config, "{}");
            Check(!AgApproval.Program.IsUnattendedEnabledOnDisk(settings, config), "legacy config default changed");
            await File.WriteAllTextAsync(config, "{\"unattendedMode\":\"bad\"}");
            Check(AgApproval.Program.IsUnattendedEnabledOnDisk(settings, config), "invalid setting did not retain enabled mode");
            foreach (var source in new[] { "guardian", "recorded_guardian" }) {
                var original = GateResponse.AuthorizedDenial("disk-" + source, "hash", "high", "fixture") with { DecisionSource = source };
                var roundtrip = JsonSerializer.Deserialize<GateResponse>(Json.Encode(original), Json.Options)!;
                var converted = ReviewGate.ApplyUnattendedMode(true, roundtrip);
                Check(ReviewGate.ClassifyDecisionSource(converted) == source, "IPC lost guardian/cache attribution");
                await ReviewGate.AuditUnattendedOverrideAsync(settings, converted);
                var applied = Directory.GetFiles(Path.Combine(settings.DataDirectory, "logs"), "*.jsonl").SelectMany(File.ReadAllLines).Select(line => JsonNode.Parse(line)!).Last();
                Check(Json.Text(applied, "decisionSource") == source && Json.Text(applied, "hookDecision") == "deny", "guardian/cache override audit attribution wrong");
            }
        });
        await test("unattended publication synchronizes final check, pending writes and live acknowledgement", async () => {
            var settings = Fresh("publication"); settings.UnattendedMode = false;
            var candidate = GateResponse.NeedsHuman("publication-id", "hash", "fixture", "upstream_unavailable");
            var written = new List<GateResponse>();
            var releaseWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = AgApproval.Program.PublishReviewAsync(settings, candidate, response => { written.Add(response); return releaseWrite.Task; });
            Check(written.Single().Decision == "force_ask", "off-mode response changed");
            var enable = AgApproval.Program.SetUnattendedModeLiveAsync(settings, new JsonObject { ["enabled"] = true });
            Check(!enable.IsCompleted && settings.UnattendedMode, "enable acknowledged before old publication drained");
            await AgApproval.Program.PublishReviewAsync(settings, candidate with { RequestId = "publication-late" }, response => { written.Add(response); return Task.CompletedTask; });
            Check(written.Last().Decision == "deny", "new publication used stale mode");
            releaseWrite.SetResult(); await first; await enable;
            await AgApproval.Program.PublishReviewAsync(settings, candidate with { RequestId = "publication-after" }, response => { written.Add(response); return Task.CompletedTask; });
            Check(written.Last().ReasonCode == "unattended_human_handoff_denied", "post-acknowledgement handoff escaped");
            var native = GateResponse.Delegate("native-publication", "hash", ReviewRoute.Native("fixture")) with {
                NativeApprovalHandoff = new GateResponse("ask", "fixture plan", "denied", "native-publication", "hash") { ReasonCode = "native_plan_approval" } };
            await AgApproval.Program.PublishReviewAsync(settings, native, response => { written.Add(response); return Task.CompletedTask; });
            Check(written.Last() is { Decision: "deny", Status: "denied", OriginalReasonCode: "native_plan_approval" }, "native publication did not recheck approval");
            var failedWrite = AgApproval.Program.PublishReviewAsync(settings, candidate, _ => Task.FromException(new IOException("fixture disconnected")));
            try { await failedWrite; } catch (IOException) { }
            await AgApproval.Program.SetUnattendedModeLiveAsync(settings, new JsonObject { ["enabled"] = true });
            Check(settings.UnattendedMode, "disconnected publication broke live switch");
        });
        await test("unattended override preserves failure status across cache upgrade and invalidation ordering", async () => {
            var settings = Fresh("cache");
            Directory.CreateDirectory(Path.Combine(settings.DataDirectory, "logs"));
            var at = DateTimeOffset.UtcNow;
            object Completed(string id, string status) => new { at, @event = "review_completed", requestId = id, status, decision = "force_ask", reasonCode = "fixture" };
            object Override(string id, string status) => new { at, @event = "review_unattended_override", requestId = id, status, decision = "deny", reasonCode = "unattended_human_handoff_denied" };
            await File.WriteAllLinesAsync(Path.Combine(settings.DataDirectory, "logs", "fixture.jsonl"), new[] {
                Json.Encode(Completed("denial", "escalated")), Json.Encode(Completed("technical", "review_failed")),
                Json.Encode(Completed("invalidated", "delegated")), Json.Encode(Override("denial", "denied")),
                Json.Encode(Override("technical", "review_failed")), Json.Encode(Override("invalidated", "denied")),
                Json.Encode(new { at, @event = "review_invalidated", requestId = "invalidated", decision = "deny", reasonCode = "action_invalidated" }) });
            var stats = UsageStats.Compute(settings.DataDirectory).Today;
            Check(stats.TotalRequests == 3 && stats.Denied == 1 && stats.Failed == 2, "override/invalidation folding wrong");
            var cachePath = Path.Combine(settings.DataDirectory, "stats-cache.json");
            var cache = JsonNode.Parse(await File.ReadAllTextAsync(cachePath))!;
            var file = cache["fixture.jsonl"]!;
            Check(file["version"]!.GetValue<int>() == 3, "stats cache version not bumped");
            file["version"] = 2; file["invalidated"] = new JsonArray();
            await File.WriteAllTextAsync(cachePath, cache.ToJsonString());
            stats = UsageStats.Compute(settings.DataDirectory).Today;
            Check(stats.TotalRequests == 3 && stats.Denied == 1 && stats.Failed == 2, "legacy cache reused stale override state");
            stats = UsageStats.Compute(settings.DataDirectory).Today;
            Check(stats.TotalRequests == 3 && stats.Denied == 1 && stats.Failed == 2, "cached overrides lost status");
        });
        await test("unattended CLI persists, hot switches, rejects malformed IPC and distinguishes offline saves", async () => {
            var settings = Fresh("ipc"); settings.UnattendedMode = false;
            settings.PipeName = "ag-unattended-test-" + Guid.NewGuid().ToString("N");
            var config = Path.Combine(scratch, "unattended-config.json");
            var doc = JsonSerializer.SerializeToNode(settings, Json.Options)!;
            doc["futureField"] = "preserve";
            await File.WriteAllTextAsync(config, doc.ToJsonString());
            async Task<JsonNode> Toggle(bool enabled)
            {
                var original = Console.Out;
                using var output = new StringWriter();
                try {
                    Console.SetOut(output);
                    Check(await AgApproval.Program.Main(["set-unattended-mode", "--config", config, "--enabled", enabled.ToString()]) == 0, "CLI failed");
                    return JsonNode.Parse(output.ToString())!;
                }
                finally { Console.SetOut(original); }
            }
            var gate = new ReviewGate(settings, new Policy(settings.PolicyDirectory), new FakeReviewer(_ => Task.FromResult("{\"outcome\":\"deny\",\"user_authorization\":\"high\"}")));
            var host = AgApproval.Program.HostAsync(settings, config);
            try {
                var status = JsonNode.Parse(await AgApproval.Program.RequestAsync(settings, new { operation = "status" }, TimeSpan.FromSeconds(5)))!;
                Check(!status["unattendedMode"]!.GetValue<bool>(), "default capability missing");
                foreach (var enabled in new[] { true, false, true }) {
                    var reply = await Toggle(enabled);
                    Check(reply["persisted"]!.GetValue<bool>() && reply["serviceRunning"]!.GetValue<bool>() && reply["liveUpdated"]!.GetValue<bool>() && reply["liveError"] == null &&
                        reply["unattendedMode"]!.GetValue<bool>() == enabled, "live toggle reply invalid");
                    Check(Settings.Load(config).UnattendedMode == enabled && settings.UnattendedMode == enabled, "persistence/live mismatch");
                    status = JsonNode.Parse(await AgApproval.Program.RequestAsync(settings, new { operation = "status" }, TimeSpan.FromSeconds(2)))!;
                    Check(status["unattendedMode"]!.GetValue<bool>() == enabled, "status stale");
                    Check((await gate.ReviewAsync(payload(), default)).Decision == (enabled ? "deny" : "force_ask"), "gate did not hot switch");
                }
                bool rejected = false;
                try { await AgApproval.Program.RequestAsync(settings, new { operation = "set_unattended_mode", enabled = "bad" }, TimeSpan.FromSeconds(2)); }
                catch (IOException) { rejected = true; }
                Check(rejected && settings.UnattendedMode, "malformed IPC accepted or mutated state");
                status = JsonNode.Parse(await AgApproval.Program.RequestAsync(settings, new { operation = "status" }, TimeSpan.FromSeconds(2)))!;
                Check(status["unattendedMode"]!.GetValue<bool>(), "host unhealthy after malformed IPC");
            }
            finally {
                await AgApproval.Program.RequestAsync(settings, new { operation = "stop" }, TimeSpan.FromSeconds(2));
                await host.WaitAsync(TimeSpan.FromSeconds(5));
            }
            var offline = await Toggle(false);
            Check(offline["persisted"]!.GetValue<bool>() && !offline["serviceRunning"]!.GetValue<bool>() && !offline["liveUpdated"]!.GetValue<bool>() && offline["liveError"] == null, "offline save misreported");
            Check(!Settings.Load(config).UnattendedMode && Json.Text(JsonNode.Parse(await File.ReadAllTextAsync(config)), "futureField") == "preserve" && !File.Exists(config + ".unattended.tmp"), "config fields or cleanup lost");
            using var hostLock = new FileStream(Path.Combine(settings.DataDirectory, settings.PipeName + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var unsynced = await Toggle(true);
            Check(unsynced["persisted"]!.GetValue<bool>() && unsynced["serviceRunning"]!.GetValue<bool>() && !unsynced["liveUpdated"]!.GetValue<bool>() &&
                !string.IsNullOrWhiteSpace(Json.Text(unsynced, "liveError")) && Settings.Load(config).UnattendedMode, "unavailable IPC treated as offline");
        });
    }
}
