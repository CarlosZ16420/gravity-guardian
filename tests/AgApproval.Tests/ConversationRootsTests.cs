using AgApproval;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

public static class ConversationRootsTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    public static async Task RunAsync(string root, string scratch, Settings baseSettings, Policy policy, Func<string, Func<Task>, Task> test)
    {
        await test("ConversationRoots primary seam accepts Orca dynamic roots and enforces ownership and path boundaries", async () =>
        {
            var seamRoot = Path.Combine(scratch, "roots-seam");
            var pattern = Path.Combine(seamRoot, "orca", "agy-sessions", "*", "brain");
            var emptySuffixPattern = Path.Combine(seamRoot, "flat-host", "sessions", "*");
            var staticRoot = Path.Combine(seamRoot, "static-brain");
            var conv = Guid.NewGuid().ToString();
            var otherConv = Guid.NewGuid().ToString();
            string[] patterns = [pattern, emptySuffixPattern];
            string[] staticRoots = [staticRoot];

            foreach (var group in new[] { "0123456789abcdef0123456789abcdef", "team_ws-01", "Alpha-Beta_99" })
            {
                var convRoot = Path.Combine(seamRoot, "orca", "agy-sessions", group, "brain", conv);
                foreach (var fileName in new[] { "transcript.jsonl", "transcript_full.jsonl" })
                {
                    var tx = Path.Combine(convRoot, ".system_generated", "logs", fileName);
                    Directory.CreateDirectory(Path.GetDirectoryName(tx)!);
                    await File.WriteAllTextAsync(tx, "{}\n");
                    var resolved = ConversationRoots.ResolveConversationRoot(tx, conv, [], [pattern]);
                    Check(string.Equals(resolved, Path.GetFullPath(convRoot), StringComparison.OrdinalIgnoreCase),
                        $"unexpected resolved root for {group}/{fileName}: {resolved}");
                    var validated = ConversationRoots.ValidateTranscriptPath(tx, conv, [], [pattern]);
                    Check(string.Equals(validated, Path.GetFullPath(convRoot), StringComparison.OrdinalIgnoreCase),
                        $"ValidateTranscriptPath returned wrong root: {validated}");
                }
            }

            var flatConvRoot = Path.Combine(seamRoot, "flat-host", "sessions", "group-1", conv);
            var flatTx = Path.Combine(flatConvRoot, ".system_generated", "logs", "transcript.jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(flatTx)!);
            await File.WriteAllTextAsync(flatTx, "{}\n");
            Check(string.Equals(ConversationRoots.ValidateTranscriptPath(flatTx, conv, [], [emptySuffixPattern]), Path.GetFullPath(flatConvRoot), StringComparison.OrdinalIgnoreCase),
                "pattern with empty suffix failed");

            var staticConvRoot = Path.Combine(staticRoot, conv);
            var staticTx = Path.Combine(staticConvRoot, ".system_generated", "logs", "transcript.jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(staticTx)!);
            await File.WriteAllTextAsync(staticTx, "{}\n");
            Check(string.Equals(ConversationRoots.ValidateTranscriptPath(staticTx, conv, staticRoots, patterns), Path.GetFullPath(staticConvRoot), StringComparison.OrdinalIgnoreCase),
                "static root regressed when patterns were present");

            var validGroup = "abcdef0123456789abcdef0123456789";
            var rejectedPaths = new[]
            {
                Path.Combine(seamRoot, "orca", "agy-sessions", validGroup, "brain", otherConv, ".system_generated", "logs", "transcript.jsonl"),
                Path.Combine(seamRoot, "orca", "agy-sessions", "brain", conv, ".system_generated", "logs", "transcript.jsonl"),
                Path.Combine(seamRoot, "orca", "agy-sessions", validGroup, "extra", "brain", conv, ".system_generated", "logs", "transcript.jsonl"),
                Path.Combine(seamRoot, "orca", "agy-sessions", "..", "brain", conv, ".system_generated", "logs", "transcript.jsonl"),
                Path.Combine(seamRoot, "orca", "agy-sessions", validGroup, "..", "other", "brain", conv, ".system_generated", "logs", "transcript.jsonl"),
                Path.Combine(seamRoot, "orca", "agy-sessions", ".", "brain", conv, ".system_generated", "logs", "transcript.jsonl"),
                Path.Combine(seamRoot, "orca", "agy-sessions", "bad:ads", "brain", conv, ".system_generated", "logs", "transcript.jsonl"),
                Path.Combine(seamRoot, "orca", "agy-sessions", "bad*seg", "brain", conv, ".system_generated", "logs", "transcript.jsonl"),
                Path.Combine(seamRoot, "orca", "agy-sessions", "bad group", "brain", conv, ".system_generated", "logs", "transcript.jsonl"),
                Path.Combine(seamRoot, "orca", "agy-sessions", new string('a', 129), "brain", conv, ".system_generated", "logs", "transcript.jsonl"),
                @"\\server\share\orca\agy-sessions\abc\brain\" + conv + @"\.system_generated\logs\transcript.jsonl"
            };
            foreach (var bad in rejectedPaths)
            {
                Check(ConversationRoots.ResolveConversationRoot(bad, conv, staticRoots, patterns) == null,
                    "ResolveConversationRoot accepted invalid path: " + bad);
                bool threw = false;
                try { ConversationRoots.ValidateTranscriptPath(bad, conv, staticRoots, patterns); }
                catch (InvalidDataException) { threw = true; }
                Check(threw, "ValidateTranscriptPath accepted invalid path: " + bad);
            }

            foreach (var badTail in new[]
            {
                Path.Combine(seamRoot, "orca", "agy-sessions", validGroup, "brain", conv, ".system_generated", "logs", "other.jsonl"),
                Path.Combine(seamRoot, "orca", "agy-sessions", validGroup, "brain", conv, "logs", "transcript.jsonl"),
                Path.Combine(seamRoot, "orca", "agy-sessions", validGroup, "brain", conv, ".system_generated", "logs", "sub", "transcript.jsonl")
            })
            {
                bool threw = false;
                try { ConversationRoots.ValidateTranscriptPath(badTail, conv, staticRoots, patterns); }
                catch (InvalidDataException) { threw = true; }
                Check(threw, "ValidateTranscriptPath accepted non-transcript tail: " + badTail);
            }

            // Reparse point at wildcard session-group directory must be rejected by both transcript validation and artifact read routing.
            var junctionTarget = Path.Combine(seamRoot, "junction-target");
            var junctionTargetTx = Path.Combine(junctionTarget, "brain", conv, ".system_generated", "logs", "transcript.jsonl");
            var junctionTargetBrief = Path.Combine(junctionTarget, "brain", conv, "scratch", "brief.md");
            Directory.CreateDirectory(Path.GetDirectoryName(junctionTargetTx)!);
            Directory.CreateDirectory(Path.GetDirectoryName(junctionTargetBrief)!);
            await File.WriteAllTextAsync(junctionTargetTx, "{}\n");
            await File.WriteAllTextAsync(junctionTargetBrief, "reparse artifact");
            var junctionGroup = Path.Combine(seamRoot, "orca", "agy-sessions", "linked-group-01");
            var psi = new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec")!)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var arg in new[] { "/d", "/c", "mklink", "/J", junctionGroup, junctionTarget })
                psi.ArgumentList.Add(arg);
            using var proc = Process.Start(psi)!;
            var outText = proc.StandardOutput.ReadToEndAsync();
            var errText = proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();
            Check(proc.ExitCode == 0, "junction creation failed: " + await outText + await errText);

            var junctionTx = Path.Combine(junctionGroup, "brain", conv, ".system_generated", "logs", "transcript.jsonl");
            var junctionBrief = Path.Combine(junctionGroup, "brain", conv, "scratch", "brief.md");
            bool rejectedReparse = false;
            try { ConversationRoots.ValidateTranscriptPath(junctionTx, conv, [], [pattern]); }
            catch (InvalidDataException ex) when (ex.Message.Contains("reparse point", StringComparison.OrdinalIgnoreCase)) { rejectedReparse = true; }
            Check(rejectedReparse, "ValidateTranscriptPath allowed a junction in the wildcard segment");
            Check(!ScopedRead.IsSafeConversationArtifact(junctionBrief, conv, [], [pattern]),
                "IsSafeConversationArtifact allowed an artifact under a wildcard junction");
        });

        await test("Settings validation enforces transcriptRootPatterns rules and portable StorageLayout resolves defaults", async () =>
        {
            foreach (var def in ConversationRoots.DefaultPatterns())
                Check(ConversationRoots.TryParsePattern(def, out _, out var err), $"default pattern rejected: {def} ({err})");

            var cfgDir = Path.Combine(scratch, "pattern-validation");
            Directory.CreateDirectory(cfgDir);
            var cfgPath = Path.Combine(cfgDir, "approval.json");
            var validPattern = Path.Combine(cfgDir, "orca", "agy-sessions", "*", "brain");

            JsonObject MakeConfig(string[] roots, string[] patterns) => new()
            {
                ["dataDirectory"] = baseSettings.DataDirectory,
                ["policyDirectory"] = baseSettings.PolicyDirectory,
                ["codexHome"] = baseSettings.CodexHome,
                ["antigravityConfigDirectory"] = baseSettings.AntigravityConfigDirectory,
                ["guardianPath"] = baseSettings.GuardianPath,
                ["transcriptRoots"] = new JsonArray(roots.Select(r => (JsonNode?)JsonValue.Create(r)).ToArray()),
                ["transcriptRootPatterns"] = new JsonArray(patterns.Select(p => (JsonNode?)JsonValue.Create(p)).ToArray())
            };

            await File.WriteAllTextAsync(cfgPath, MakeConfig([], [validPattern]).ToJsonString());
            var loadedPatternOnly = Settings.Load(cfgPath);
            Check(loadedPatternOnly.TranscriptRoots.Length == 0 && loadedPatternOnly.TranscriptRootPatterns.SequenceEqual([validPattern]),
                "Settings.Load failed with empty transcriptRoots and valid transcriptRootPatterns");

            await File.WriteAllTextAsync(cfgPath, MakeConfig([], []).ToJsonString());
            bool rejectedBothEmpty = false;
            try { Settings.Load(cfgPath); }
            catch (InvalidDataException) { rejectedBothEmpty = true; }
            Check(rejectedBothEmpty, "Settings.Load accepted both transcriptRoots and transcriptRootPatterns empty");

            var invalidPatterns = new[]
            {
                @"relative\*\brain",
                @"C:\fixed\no\wildcard\brain",
                @"C:\host\sessions\*\sub\*\brain",
                @"C:\host\sessions\**\brain",
                @"C:\host\sessions\pre*\brain",
                @"C:\host\sessions\*suf\brain",
                @"C:\host\sessions\?\brain",
                @"C:\host\sessions\[a]\*\brain",
                @"C:\*\brain",
                @"C:\Root\*\brain",
                @"\\server\share\*\brain",
                @"%APPDATA%\orca\agy-sessions\*\brain",
                @"$HOME\orca\agy-sessions\*\brain",
                @"C:\host\..\agy-sessions\*\brain",
                @"C:\host\.\agy-sessions\*\brain",
                @"C:\host\agy:ads\*\brain"
            };
            foreach (var invalid in invalidPatterns)
            {
                await File.WriteAllTextAsync(cfgPath, MakeConfig(baseSettings.TranscriptRoots, [invalid]).ToJsonString());
                bool rejected = false;
                try { Settings.Load(cfgPath); }
                catch (InvalidDataException) { rejected = true; }
                Check(rejected, "Settings.Load accepted invalid pattern: " + invalid);
            }

            // Portable layout resolution
            var portableRoot = Path.Combine(scratch, "portable-layout-test");
            var portableCfgDir = Path.Combine(portableRoot, "config");
            var portableDataDir = Path.Combine(portableRoot, "data");
            var portableAppDir = Path.Combine(portableRoot, "app");
            var portableGeminiDir = Path.Combine(scratch, "portable-gemini");
            var portableAgDir = Path.Combine(portableGeminiDir, "config");
            Directory.CreateDirectory(portableCfgDir);
            Directory.CreateDirectory(portableDataDir);
            Directory.CreateDirectory(Path.Combine(portableAppDir, "native"));
            Directory.CreateDirectory(Path.Combine(portableAgDir, "plugins", "gravity-guardian"));
            File.Copy(baseSettings.GuardianPath, Path.Combine(portableAppDir, "native", "ag-guardian-host.exe"), true);
            await File.WriteAllTextAsync(Path.Combine(portableRoot, "portable.json"), "{\"storageMode\":\"portable\",\"layoutVersion\":1}");
            await File.WriteAllTextAsync(Path.Combine(portableAgDir, "plugins", "gravity-guardian", "binding.json"),
                Json.Encode(new { storageMode = "portable", portableRoot }));
            var portableApprovalPath = Path.Combine(portableCfgDir, "approval.json");
            await File.WriteAllTextAsync(portableApprovalPath, "{\"schemaVersion\":2}");

            await File.WriteAllTextAsync(Path.Combine(portableDataDir, "installation.json"),
                Json.Encode(new { geminiRoot = portableGeminiDir }));
            var portableDefault = Settings.Load(portableApprovalPath);
            Check(portableDefault.TranscriptRootPatterns.SequenceEqual(ConversationRoots.DefaultPatterns()),
                "portable StorageLayout did not populate default transcriptRootPatterns");

            var customPattern = Path.Combine(portableRoot, "custom", "host", "*", "brain");
            await File.WriteAllTextAsync(Path.Combine(portableDataDir, "installation.json"),
                Json.Encode(new { geminiRoot = portableGeminiDir, transcriptRootPatterns = new[] { customPattern } }));
            var portableCustom = Settings.Load(portableApprovalPath);
            Check(portableCustom.TranscriptRootPatterns.SequenceEqual([customPattern]),
                "portable StorageLayout did not honor explicit installation.json transcriptRootPatterns");

            await File.WriteAllTextAsync(Path.Combine(portableDataDir, "installation.json"),
                Json.Encode(new { geminiRoot = portableGeminiDir, transcriptRootPatterns = Array.Empty<string>() }));
            var portableEmptyOverride = Settings.Load(portableApprovalPath);
            Check(portableEmptyOverride.TranscriptRootPatterns.Length == 0,
                "portable StorageLayout did not honor explicit empty transcriptRootPatterns");
        });

        await test("Orca dynamic root end-to-end passes ReviewContext, artifact routing, and fallback native routing", async () =>
        {
            var orcaScratch = Path.Combine(scratch, "orca-e2e");
            var orcaWorkspace = Path.Combine(orcaScratch, "ws");
            Directory.CreateDirectory(orcaWorkspace);
            var orcaGroupBrain = Path.Combine(orcaScratch, "agy-sessions", "8f3c2a1b09e44d7788aabbccddeeff00", "brain");
            var conv = Guid.NewGuid().ToString();
            var convRoot = Path.Combine(orcaGroupBrain, conv);
            var txPath = Path.Combine(convRoot, ".system_generated", "logs", "transcript.jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(txPath)!);
            var userLine = Json.Encode(new { step_index = 0, source = "USER_EXPLICIT", type = "USER_INPUT", content = "Read scratch brief and check status." });
            await File.WriteAllTextAsync(txPath, userLine + "\n");

            var scratchBrief = Path.Combine(convRoot, "scratch", "brief.md");
            var stepOut = Path.Combine(convRoot, ".system_generated", "steps", "12", "output.txt");
            var taskLog = Path.Combine(convRoot, ".system_generated", "tasks", "task-1.log");
            var scratchEnv = Path.Combine(convRoot, "scratch", ".env");
            var foreignBrief = Path.Combine(orcaGroupBrain, Guid.NewGuid().ToString(), "scratch", "brief.md");
            foreach (var f in new[] { scratchBrief, stepOut, taskLog, scratchEnv, foreignBrief })
            {
                Directory.CreateDirectory(Path.GetDirectoryName(f)!);
                await File.WriteAllTextAsync(f, "fixture\n");
            }

            var orcaSettings = JsonSerializer.Deserialize<Settings>(Json.Encode(baseSettings), Json.Options)!;
            orcaSettings.DataDirectory = Path.Combine(orcaScratch, "data");
            orcaSettings.TranscriptRoots = [];
            orcaSettings.TranscriptRootPatterns = [Path.Combine(orcaScratch, "agy-sessions", "*", "brain")];

            JsonNode MakeRead(string targetPath, int stepIdx = 1) => new JsonObject
            {
                ["conversationId"] = conv,
                ["stepIdx"] = stepIdx,
                ["transcriptPath"] = txPath,
                ["workspacePaths"] = new JsonArray(orcaWorkspace),
                ["toolCall"] = new JsonObject
                {
                    ["name"] = "read_file",
                    ["args"] = new JsonObject { ["Path"] = targetPath }
                }
            };

            var cmdInput = await ReviewContext.BuildAsync(new JsonObject
            {
                ["conversationId"] = conv,
                ["stepIdx"] = 1,
                ["transcriptPath"] = txPath,
                ["workspacePaths"] = new JsonArray(orcaWorkspace),
                ["toolCall"] = new JsonObject
                {
                    ["name"] = "run_command",
                    ["args"] = new JsonObject { ["CommandLine"] = $"local-cli '{scratchBrief}'", ["Cwd"] = orcaWorkspace }
                }
            }, orcaSettings, default);
            var cmdDoc = JsonNode.Parse(cmdInput.Prompt)!;
            Check(cmdDoc["referenced_file_states"]!.AsArray().Any(s =>
                    string.Equals(Json.Text(s, "path"), scratchBrief, StringComparison.OrdinalIgnoreCase) &&
                    Json.Text(s, "content_source") == "conversation_scratch_text_snapshot"),
                "ReviewContext did not resolve conversation scratch root under Orca dynamic pattern");

            foreach (var safe in new[] { scratchBrief, stepOut, taskLog })
            {
                var route = await ReviewRouting.EvaluateAsync(await ReviewContext.BuildAsync(MakeRead(safe), orcaSettings, default), orcaSettings, default);
                Check(route is { Route: "native", RuleId: "conversation_artifact_read" },
                    $"Orca conversation artifact fell back to model: {safe} -> {route.Route}/{route.RuleId}/{route.Reason}");
            }

            foreach (var unsafePath in new[] { foreignBrief, txPath, scratchEnv })
            {
                var route = await ReviewRouting.EvaluateAsync(await ReviewContext.BuildAsync(MakeRead(unsafePath), orcaSettings, default), orcaSettings, default);
                Check(route.Route == "model", $"unsafe Orca path routed natively: {unsafePath}");
            }

            // Recoverable transcript overlap triggers fallback native routing (Codex.cs:291).
            var overlap1 = new JsonObject { ["step_index"] = 1, ["source"] = "MODEL", ["type"] = "PLANNER_RESPONSE", ["tool_calls"] = new JsonArray(new JsonObject { ["name"] = "read_file", ["args"] = new JsonObject { ["Path"] = scratchBrief } }) };
            var overlap2 = new JsonObject { ["step_index"] = 2, ["source"] = "MODEL", ["type"] = "PLANNER_RESPONSE", ["tool_calls"] = new JsonArray(new JsonObject { ["name"] = "read_file", ["args"] = new JsonObject { ["Path"] = taskLog } }) };
            await File.WriteAllTextAsync(txPath, userLine + "\n" + overlap1.ToJsonString() + "\n" + overlap2.ToJsonString() + "\n");
            var gate = new ReviewGate(orcaSettings, policy, new FakeReviewer(_ => Task.FromResult("{\"outcome\":\"allow\"}")));
            var fallbackRes = await gate.ReviewAsync(MakeRead(scratchBrief, stepIdx: 3), default);
            Check(fallbackRes.Decision == "allow" && fallbackRes.Status == "delegated",
                "Orca fallback native read failed during transcript overlap: " + Json.Encode(fallbackRes));
        });

        await test("CLI-only config.json without userSettings succeeds in PermissionSnapshot, schema, routing, and ProtectedPathDelegation", async () =>
        {
            var cliRoot = Path.Combine(scratch, "cli-only");
            var cliConfigDir = Path.Combine(cliRoot, "config");
            var cliDataDir = Path.Combine(cliRoot, "data");
            var cliTranscriptRoot = Path.Combine(cliRoot, "brain");
            var conv = Guid.NewGuid().ToString();
            var txPath = Path.Combine(cliTranscriptRoot, conv, ".system_generated", "logs", "transcript.jsonl");
            Directory.CreateDirectory(cliConfigDir);
            Directory.CreateDirectory(cliDataDir);
            Directory.CreateDirectory(Path.GetDirectoryName(txPath)!);
            await File.WriteAllTextAsync(txPath, Json.Encode(new { step_index = 0, source = "USER_EXPLICIT", type = "USER_INPUT", content = "Inspect repository files." }) + "\n");

            var agConfigPath = Path.Combine(cliConfigDir, "config.json");
            const string initialConfig = "{\"plugins\":{\"demo\":{\"enabled\":true}}}";
            await File.WriteAllTextAsync(agConfigPath, initialConfig);

            var cliSettings = JsonSerializer.Deserialize<Settings>(Json.Encode(baseSettings), Json.Options)!;
            cliSettings.AntigravityConfigDirectory = cliConfigDir;
            cliSettings.DataDirectory = cliDataDir;
            cliSettings.TranscriptRoots = [cliTranscriptRoot];
            cliSettings.TranscriptRootPatterns = [];

            var snap = PermissionSnapshot.Read(cliSettings, new JsonArray(scratch));
            Check(Json.Text(snap["sources"]![0], "kind") == "global_config_without_user_settings",
                "missing userSettings source kind mismatch: " + snap["sources"]!.ToJsonString());
            Check(snap["configured_permission_preset"] == null,
                "missing userSettings must leave configured_permission_preset null");
            Check(snap["unknowns"]!.AsArray().Any(u => u!.GetValue<string>().Contains("userSettings", StringComparison.Ordinal)),
                "missing userSettings note absent from unknowns");
            Check(snap["global_settings"]!["permissionGrants"]!["allow"]!.AsArray().Count == 0,
                "missing userSettings did not produce empty permission grants");

            var wsFile = Path.Combine(scratch, "cli-read-target.txt");
            await File.WriteAllTextAsync(wsFile, "ok\n");
            var readPayload = new JsonObject
            {
                ["conversationId"] = conv,
                ["stepIdx"] = 1,
                ["transcriptPath"] = txPath,
                ["workspacePaths"] = new JsonArray(scratch),
                ["toolCall"] = new JsonObject
                {
                    ["name"] = "read_file",
                    ["args"] = new JsonObject { ["Path"] = wsFile }
                }
            };
            var input = await ReviewContext.BuildAsync(readPayload, cliSettings, default);
            var contractDir = Path.Combine(root, ".local", "contract");
            Directory.CreateDirectory(contractDir);
            await File.WriteAllTextAsync(Path.Combine(contractDir, "input-cli-only.json"), input.Prompt);

            Check((await ReviewRouting.EvaluateAsync(input, cliSettings, default)).Route == "model",
                "CLI-only config without userSettings must not route read_file natively");
            var focusPayload = JsonNode.Parse(Json.Encode(new
            {
                conversationId = conv,
                stepIdx = 1,
                transcriptPath = txPath,
                workspacePaths = new[] { scratch },
                toolCall = new { name = "update_focus", args = new { focus = "Checking status" } }
            }))!;
            Check((await ReviewRouting.EvaluateAsync(await ReviewContext.BuildAsync(focusPayload, cliSettings, default), cliSettings, default)).Route == "model",
                "CLI-only config without userSettings must not route update_focus natively");

            // Malformed userSettings must still throw.
            await File.WriteAllTextAsync(agConfigPath, "{\"userSettings\":\"bad\"}");
            bool threwMalformed = false;
            try { PermissionSnapshot.Read(cliSettings, new JsonArray(scratch)); }
            catch (InvalidDataException) { threwMalformed = true; }
            Check(threwMalformed, "malformed userSettings did not throw");

            // ProtectedPathDelegation lifecycle on CLI-only config.json.
            await File.WriteAllTextAsync(agConfigPath, initialConfig);
            Check(ProtectedPathDelegation.Sync(cliSettings, hostActive: false, hostVersionOverride: "2.35.1").Length == 0,
                "inactive sync on CLI-only config returned grants");
            Check(await File.ReadAllTextAsync(agConfigPath) == initialConfig,
                "inactive sync modified CLI-only config.json");

            var mounted = ProtectedPathDelegation.Sync(cliSettings, hostActive: true, hostVersionOverride: "2.35.1");
            Check(mounted.Length > 0, "active sync on CLI-only config did not mount grants");
            var withGrants = JsonNode.Parse(await File.ReadAllTextAsync(agConfigPath))!.AsObject();
            Check(withGrants["userSettings"]?["globalPermissionGrants"]?["allow"] is JsonArray,
                "active sync did not materialize userSettings.globalPermissionGrants.allow");

            Check(ProtectedPathDelegation.Sync(cliSettings, hostActive: false, hostVersionOverride: "2.35.1").Length == 0,
                "revocation did not clear grants");
            var afterRevoke = JsonNode.Parse(await File.ReadAllTextAsync(agConfigPath))!.AsObject();
            Check(!afterRevoke.ContainsKey("userSettings") && afterRevoke["plugins"]?["demo"]?["enabled"]?.GetValue<bool>() == true,
                "revocation left empty userSettings behind or lost plugins: " + afterRevoke.ToJsonString());

            // If user added a key inside userSettings before revoke, preserve userSettings and remove only empty globalPermissionGrants.
            ProtectedPathDelegation.Sync(cliSettings, hostActive: true, hostVersionOverride: "2.35.1");
            var edited = JsonNode.Parse(await File.ReadAllTextAsync(agConfigPath))!.AsObject();
            edited["userSettings"]!.AsObject()["customKey"] = "keep-me";
            await File.WriteAllTextAsync(agConfigPath, edited.ToJsonString());
            ProtectedPathDelegation.Sync(cliSettings, hostActive: false, hostVersionOverride: "2.35.1");
            var afterUserEditRevoke = JsonNode.Parse(await File.ReadAllTextAsync(agConfigPath))!.AsObject();
            Check(afterUserEditRevoke["userSettings"]?["customKey"]?.GetValue<string>() == "keep-me" &&
                  !afterUserEditRevoke["userSettings"]!.AsObject().ContainsKey("globalPermissionGrants"),
                "revocation either removed non-empty userSettings or left empty globalPermissionGrants: " + afterUserEditRevoke.ToJsonString());
        });

        await test("IdentifyHost, DetectOrca, and set-host-takeover CLI/IPC/bypass behave accurately", async () =>
        {
            var hostRoot = Path.Combine(scratch, "host-isolation");
            var agStaticRoot = Path.Combine(hostRoot, "antigravity", "brain");
            var orcaStaticRoot = Path.Combine(hostRoot, "orca", "agy-sessions", "manual1", "brain");
            var orcaPattern = Path.Combine(hostRoot, "orca-dyn", "agy-sessions", "*", "brain");
            var conv = Guid.NewGuid().ToString();

            var hostSettings = JsonSerializer.Deserialize<Settings>(Json.Encode(baseSettings), Json.Options)!;
            hostSettings.DataDirectory = Path.Combine(hostRoot, "data");
            hostSettings.AntigravityConfigDirectory = Path.Combine(hostRoot, "gemini", "config");
            hostSettings.TranscriptRoots = [agStaticRoot, orcaStaticRoot];
            hostSettings.TranscriptRootPatterns = [orcaPattern];
            hostSettings.PipeName = "ag-host-takeover-test-" + Guid.NewGuid().ToString("N");

            var agTx = Path.Combine(agStaticRoot, conv, ".system_generated", "logs", "transcript.jsonl");
            var orcaDynTx = Path.Combine(hostRoot, "orca-dyn", "agy-sessions", "sess_01", "brain", conv, ".system_generated", "logs", "transcript.jsonl");
            var orcaManualTx = Path.Combine(orcaStaticRoot, conv, ".system_generated", "logs", "transcript.jsonl");

            var agPayload = new JsonObject { ["conversationId"] = conv, ["transcriptPath"] = agTx };
            var orcaDynPayload = new JsonObject { ["conversationId"] = conv, ["transcriptPath"] = orcaDynTx };
            var orcaManualPayload = new JsonObject { ["conversationId"] = conv, ["transcriptPath"] = orcaManualTx };
            var agSessionPayload = new JsonObject { ["artifactDirectoryPath"] = Path.Combine(agStaticRoot, conv) };
            var orcaSessionPayload = new JsonObject { ["artifactDirectoryPath"] = Path.Combine(hostRoot, "orca-dyn", "agy-sessions", "sess_01", "brain", conv) };
            var spoofPayload = new JsonObject
            {
                ["conversationId"] = conv,
                ["stepIdx"] = 1,
                ["transcriptPath"] = Path.Combine(hostRoot, "other", "brain", conv, "transcript.jsonl"),
                ["toolCall"] = new JsonObject { ["name"] = "run_command", ["args"] = new JsonObject { ["CommandLine"] = "echo hi" } }
            };

            Check(ConversationRoots.IdentifyHost(agPayload, hostSettings) == HostKind.Antigravity, "Antigravity static tx not identified");
            Check(ConversationRoots.IdentifyHost(orcaDynPayload, hostSettings) == HostKind.Orca, "Orca dynamic tx not identified");
            Check(ConversationRoots.IdentifyHost(orcaManualPayload, hostSettings) == HostKind.Orca, "Orca manual static tx not identified");
            Check(ConversationRoots.IdentifyHost(agSessionPayload, hostSettings) == HostKind.Antigravity, "Antigravity artifact prefix not identified");
            Check(ConversationRoots.IdentifyHost(orcaSessionPayload, hostSettings) == HostKind.Orca, "Orca artifact prefix not identified");
            Check(ConversationRoots.IdentifyHost(spoofPayload, hostSettings) == HostKind.Unknown, "Spoofed path should be Unknown");

            var prevOrcaEnv = Environment.GetEnvironmentVariable("ORCA_SESSION_ID");
            try
            {
                Environment.SetEnvironmentVariable("ORCA_SESSION_ID", null);
                Check(ConversationRoots.IdentifyHost(new JsonObject(), hostSettings) == HostKind.Unknown, "Empty payload without env should be Unknown");
                Environment.SetEnvironmentVariable("ORCA_SESSION_ID", "orca-session-123");
                Check(ConversationRoots.IdentifyHost(new JsonObject(), hostSettings) == HostKind.Orca, "ORCA_SESSION_ID fallback not identified");
            }
            finally
            {
                Environment.SetEnvironmentVariable("ORCA_SESSION_ID", prevOrcaEnv);
            }

            // DetectOrca: configured file + nonexistent file never throws
            var fakeOrcaExe = Path.Combine(hostRoot, "fake-orca", "Orca.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(fakeOrcaExe)!);
            await File.WriteAllBytesAsync(fakeOrcaExe, []);
            var configuredOrca = EnvironmentDiscovery.DetectOrca(fakeOrcaExe);
            Check(configuredOrca.Found && string.Equals(configuredOrca.Path, Path.GetFullPath(fakeOrcaExe), StringComparison.OrdinalIgnoreCase) &&
                  configuredOrca.Source == "configured", "DetectOrca configured path failed");
            var probeNoThrow = EnvironmentDiscovery.DetectOrca(Path.Combine(hostRoot, "missing", "Orca.exe"));
            Check(probeNoThrow != null && probeNoThrow.Source != "configured", "DetectOrca unexpected configured match");

            // Setup config.json + approval.json for CLI/IPC + ProtectedPathDelegation + selective hook bypass
            Directory.CreateDirectory(hostSettings.AntigravityConfigDirectory);
            await File.WriteAllTextAsync(Path.Combine(hostSettings.AntigravityConfigDirectory, "config.json"),
                "{\"userSettings\":{\"permissionPreset\":\"AGENT_PERMISSION_PRESET_DEFAULT\"}}");
            Directory.CreateDirectory(Path.GetDirectoryName(agTx)!);
            Directory.CreateDirectory(Path.GetDirectoryName(orcaDynTx)!);
            await File.WriteAllTextAsync(agTx, "{}\n");
            await File.WriteAllTextAsync(orcaDynTx, "{}\n");
            Directory.CreateDirectory(hostSettings.DataDirectory);

            var cfgPath = Path.Combine(hostRoot, "approval.json");
            await File.WriteAllTextAsync(cfgPath, JsonSerializer.SerializeToNode(hostSettings, Json.Options)!.ToJsonString());

            async Task<JsonNode> ToggleHostAsync(string hostName, bool enabled)
            {
                var prevOut = Console.Out;
                using var sw = new StringWriter();
                try
                {
                    Console.SetOut(sw);
                    Check(await AgApproval.Program.Main(["set-host-takeover", "--config", cfgPath, "--host", hostName, "--enabled", enabled.ToString()]) == 0,
                        $"set-host-takeover {hostName}={enabled} failed");
                    return JsonNode.Parse(sw.ToString())!;
                }
                finally { Console.SetOut(prevOut); }
            }

            async Task<string> InvokeHookAsync(string cmd, string inputText)
            {
                var assembly = typeof(AgApproval.Program).Assembly.Location;
                var start = new ProcessStartInfo(Environment.ProcessPath!)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                    start.ArgumentList.Add(assembly);
                else
                    start.FileName = Path.Combine(Path.GetDirectoryName(assembly)!, "gravity-guardian.exe");
                foreach (var arg in new[] { cmd, "--config", cfgPath }) start.ArgumentList.Add(arg);
                using var child = Process.Start(start)!;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var stdoutTask = child.StandardOutput.ReadToEndAsync(timeout.Token);
                var stderrTask = child.StandardError.ReadToEndAsync(timeout.Token);
                await child.StandardInput.WriteAsync(inputText.AsMemory(), timeout.Token);
                child.StandardInput.Close();
                await child.WaitForExitAsync(timeout.Token);
                var errOut = await stderrTask;
                Check(child.ExitCode == 0, $"hook {cmd} exited {child.ExitCode}: {errOut}");
                return (await stdoutTask).Trim();
            }

            var liveHost = AgApproval.Program.HostAsync(hostSettings, cfgPath);
            try
            {
                JsonNode? status = null;
                for (int i = 0; i < 30; i++)
                {
                    try
                    {
                        status = JsonNode.Parse(await AgApproval.Program.RequestAsync(hostSettings, new { operation = "status" }, TimeSpan.FromSeconds(1)));
                        if (status != null) break;
                    }
                    catch { await Task.Delay(50); }
                }
                Check(status != null && status["takeoverAntigravity"]!.GetValue<bool>() && status["takeoverOrca"]!.GetValue<bool>(),
                    "status missing default true host takeover flags");
                Check(ProtectedPathDelegation.ReadOwnedGrants(hostSettings.DataDirectory).Count > 0,
                    "delegated grants not mounted when both hosts active");

                // Disable Orca only: Orca review/session/post bypass without audit log entries, grants revoked
                var orcaOff = await ToggleHostAsync("orca", false);
                Check(orcaOff["persisted"]!.GetValue<bool>() && orcaOff["liveUpdated"]!.GetValue<bool>() &&
                      orcaOff["takeoverAntigravity"]!.GetValue<bool>() && !orcaOff["takeoverOrca"]!.GetValue<bool>(),
                    "set-host-takeover orca=false reply invalid");
                Check(ProtectedPathDelegation.ReadOwnedGrants(hostSettings.DataDirectory).Count == 0,
                    "delegated grants not revoked when Orca takeover disabled");

                var logsDir = Path.Combine(hostSettings.DataDirectory, "logs");
                var orcaReviewOut = await InvokeHookAsync("review", orcaDynPayload.ToJsonString());
                Check(JsonNode.Parse(orcaReviewOut)?["decision"]?.GetValue<string>() == "allow", "Orca review did not bypass when Orca off: " + orcaReviewOut);
                Check(await InvokeHookAsync("session", orcaSessionPayload.ToJsonString()) == "{}", "Orca session did not bypass");
                Check(await InvokeHookAsync("post", orcaDynPayload.ToJsonString()) == "{}", "Orca post did not bypass");
                var logLinesAfterOrcaBypass = Directory.Exists(logsDir) ? Directory.GetFiles(logsDir, "*.jsonl").Sum(f => File.ReadAllLines(f).Length) : 0;
                Check(logLinesAfterOrcaBypass == 1, $"Orca bypass unexpectedly wrote audit entries (lines={logLinesAfterOrcaBypass})");

                // Spoofed/unknown path fails closed while Antigravity is still ON
                var spoofReviewOut = await InvokeHookAsync("review", spoofPayload.ToJsonString());
                Check(JsonNode.Parse(spoofReviewOut)?["decision"]?.GetValue<string>() != "allow",
                    "Spoofed path bypassed while Antigravity takeover still active: " + spoofReviewOut);

                // Flip: Orca ON, Antigravity OFF -> Antigravity bypasses, grants remain revoked
                var agOff = await ToggleHostAsync("antigravity", false);
                var orcaOn = await ToggleHostAsync("orca", true);
                Check(!agOff["takeoverAntigravity"]!.GetValue<bool>() && orcaOn["takeoverOrca"]!.GetValue<bool>(), "flip failed");
                Check(ProtectedPathDelegation.ReadOwnedGrants(hostSettings.DataDirectory).Count == 0,
                    "delegated grants restored prematurely while Antigravity off");
                var agReviewOut = await InvokeHookAsync("review", agPayload.ToJsonString());
                Check(JsonNode.Parse(agReviewOut)?["decision"]?.GetValue<string>() == "allow", "Antigravity review did not bypass when AG off");
                Check(await InvokeHookAsync("session", agSessionPayload.ToJsonString()) == "{}", "Antigravity session did not bypass");

                // Disable both -> global fast-path bypass handles even invalid/unparseable payloads immediately
                var orcaOffBoth = await ToggleHostAsync("orca", false);
                Check(!orcaOffBoth["takeoverAntigravity"]!.GetValue<bool>() && !orcaOffBoth["takeoverOrca"]!.GetValue<bool>(), "both-off toggle failed");
                Check(JsonNode.Parse(await InvokeHookAsync("review", "invalid-or-bypassed"))?["decision"]?.GetValue<string>() == "allow",
                    "Both-off global fast-path review did not bypass");
                Check(await InvokeHookAsync("session", "invalid-or-bypassed") == "{}", "Both-off session did not bypass");
                Check(await InvokeHookAsync("post", "invalid-or-bypassed") == "{}", "Both-off post did not bypass");

                // Re-enable both -> grants restored
                var agOn = await ToggleHostAsync("antigravity", true);
                var orcaOnBoth = await ToggleHostAsync("orca", true);
                Check(agOn["takeoverAntigravity"]!.GetValue<bool>() && orcaOnBoth["takeoverOrca"]!.GetValue<bool>(), "re-enable failed");
                Check(ProtectedPathDelegation.ReadOwnedGrants(hostSettings.DataDirectory).Count > 0,
                    "delegated grants not restored when both hosts re-enabled");
            }
            finally
            {
                await AgApproval.Program.RequestAsync(hostSettings, new { operation = "stop" }, TimeSpan.FromSeconds(2));
                await liveHost.WaitAsync(TimeSpan.FromSeconds(5));
            }
        });
    }
}
