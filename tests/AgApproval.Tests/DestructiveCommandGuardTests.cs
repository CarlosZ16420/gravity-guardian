using AgApproval;
using System.Text.Json;
using System.Text.Json.Nodes;

public static class DestructiveCommandGuardTests
{
    // These proposals are ONLY strings. No shell, real target, or real Reviewer executes them.
    private static readonly string[] CmdCommands = [
        """
        cmd /c rd /s /q Z:\FakeLab\obsolete
        """,
        """
        cmd /c "rd /s /q \"Z:\FakeLab\obsolete\"
        """,
        """
        cmd /c "rd /s /q \"Z:\FakeLab\obsolete\""
        """,
        """
        cmd /c "rd /s /q Z:\FakeLab\obsolete\"
        """,
        """
        cmd.exe /d /c rd /q /S Z:\FakeLab\obsolete
        """,
        """
        cmd /a /u /q /d /k "echo ready && rmdir /q /S Z:\FakeLab\obsolete"
        """,
        """
        cmd /c "echo ready & rd /s /q Z:\FakeLab\obsolete"
        """,
        """
        cmd /c 'echo ready || rmdir /s Z:\FakeLab\obsolete'
        """,
        """
        & 'Z:\FakeLab\cmd.exe' /d /c 'rd /s Z:\FakeLab\obsolete'
        """,
        """
        Get-Date; CMD.EXE /D /C rd /S Z:\FakeLab\obsolete
        """,
        """
        cmd /c "echo \"rd /s\" && rd /s Z:\FakeLab\obsolete"
        """,
        @"cmd /c rd /s /q Z:\ -WhatIf",
        @"cmd /c rd/s/q Z:\obsolete",
        @"cmd /c rd /s/q Z:\obsolete",
        @"cmd /c ""rd"" /s /q ""Z:\obsolete""",
        @"cmd /c ""echo hi"" && ""rd /s /q Z:\obsolete""",
        @"cmd /c \""rd\"" /s /q \""Z:\obsolete\""",
        @"cmd /c @rd/s/q Z:\obsolete",
        @"cmd /c @Z:\fake\rmdir.exe/s/q Z:\obsolete",
        @"cmd /c Z:rmdir.exe /s/q Z:\obsolete",
        @"cmd /c ""@Z:\fake\rd.exe"" /s/q ""Z:\obsolete""",
        @"cmd /c rd /s Z:\obsolete -WhatIf:$true",
        """
        cmd /c del /s /q \"Z:\FakeLab\project\"
        """,
        @"cmd /c erase /s /q Z:\*.*",
        @"cmd /c del/s/q Z:\FakeLab\project",
        @"cmd /c ERASE/S/Q Z:\FakeLab\project",
        @"cmd /c del /s/q Z:\FakeLab\project",
        @"cmd /c echo ready && erase /S Z:\FakeLab\project"
    ];
    private static readonly string[] RootCommands = [
        """
        Remove-Item -Path 'Z:\' -Recurse -Force
        """,
        """
        rm -r -fo Z:\
        """,
        """
        rd /s /q Z:\
        """,
        """
        rmdir /q /S Z:\
        """,
        """
        Remove-Item -Lit '\\srv\share' -rec
        """,
        """
        ri -Recurse:$true Z:\a\..
        """,
        """
        del -re Z:\.
        """,
        """
        erase -Recurse Z:
        """,
        """
        Microsoft.PowerShell.Management\Remove-Item -LiteralPath '\\?\Z:\' -Recurse
        """,
        """
        Remove-Item -r -Path Z:/
        """,
        """
        Remove-Item -r /
        """,
        """
        Remove-Item -r \
        """,
        """
        Remove-Item -r '\\srv\share\a\..\'
        """,
        """
        Remove-Item -r '\\?\UNC\srv\share\'
        """,
        """
        Remove-Item -r -LiteralPath:'Z:\'
        """,
        """
        Remove-Item -r 'Z:\FakeLab\safe','Z:\'
        """,
        """
        & 'Remove-Item' -r Z:\
        """,
        """
        Get-Date | Remove-Item -r Z:\
        """,
        "Remove-Item -Recurse `\r\n Z:\\",
        @"Remove`-Item -r Z:\",
        @"&'Remove-Item' -r Z:\",
        @"Get-Date && rm -r Z:\",
        @"Remove-Item -r Z:\ -WhatIf:$false",
        @"Remove-Item -r Z:\ -WhatIf:$null",
        @"Remove-Item -r Z:\ -WhatIf:($false)",
        @"Remove-Item -r Z:\ -WhatIf:($true)",
        @"Remove-Item -r Z:\ -WhatIf:0",
        @"Remove-Item -r Z:\ -WhatIf:$anything",
        @"Remove-Item -r Z:\ -w",
        @"Remove-Item -r Z:\ -WarningAction SilentlyContinue",
        @"(Remove-Item -Recurse -LiteralPath 'Z:\')",
        @"$(Remove-Item -Recurse -LiteralPath 'Z:\')",
        @"& { Remove-Item -Recurse -LiteralPath 'Z:\' }",
        @". { Remove-Item -Recurse -LiteralPath 'Z:\' }",
        @"& { Get-Date; (Remove-Item -r 'Z:\') }",
        @"Remove-Item -r -Path 'Z:\ok', 'Z:\'",
        @"Remove-Item -r 'Z:\ok', 'Z:\'",
        @"Remove-Item -r -LiteralPath:'Z:\ok', 'Z:\'",
        @"Remove-Item <# harmless #> -r Z:\",
        @"Remove-Item -Recurse Z:\*",
        @"Remove-Item -Recurse Z:\*.*",
        @"Remove-Item -Recurse \\?\Z:\*",
        @"Remove-Item -Recurse \\?\Z:\*.*",
        @"Remove-Item -Recurse \\server\share\*",
        @"Remove-Item -Recurse \\server\share\*.*",
        @"Remove-Item -Recurse \\?\UNC\server\share\*",
        @"Remove-Item -Recurse \*",
        @"Remove-Item -Recurse \*.*",
        @"Remove-Item -Recurse Z:/a/../*"
    ];
    private static readonly string[] DynamicCommands = [
        """
        Remove-Item -Recurse -Force "$targetDir"
        """,
        """
        rm -r $(Get-Path)
        """,
        """
        ri -re ${targetDir}
        """,
        """
        del -rec $env:FAKE_TARGET
        """,
        """
        Remove-Item -r (Join-Path 'Z:\FakeLab' 'obsolete')
        """,
        """
        Remove-Item -r -Lit:"Z:\FakeLab\$targetDir"
        """
    ];
    private static readonly string[] SafeCommands = [
        """
        Remove-Item -LiteralPath 'Z:\FakeLab\obsolete' -Recurse
        """,
        """
        Remove-Item -r 'Z:\FakeLab\$literal'
        """,
        """
        cmd /c "echo rd /s /q Z:\"
        """,
        """
        Write-Output "rm -rf Z:\"
        """,
        """
        Select-String "rd /s"
        """,
        """
        Remove-Item -Recurse Z:\ -WhatIf
        """,
        """
        rm -r "$targetDir" -WhatIf
        """,
        """
        Remove-Item -Recurse:$false Z:\
        """,
        """
        rd /q Z:\
        """,
        """
        cmd /d /c "echo 'rd /s Z:\'"
        """,
        """
        'Remove-Item -r Z:\'; "rd /s Z:\"
        """,
        """
        echo rd /s Z:\; Write-Output 'Remove-Item -r $targetDir'
        """,
        """
        Remove-Item -r 'Z:\FakeLab\it''s safe'
        """,
        """
        Remove-Item -r "Z:\FakeLab\`$literal"
        """,
        """
        Remove-Item -r Z:\FakeLab -Filter '$pattern'
        """,
        """
        # Remove-Item -r Z:\
        """,
        """
        cmd /c rmdir /q Z:\FakeLab\obsolete
        """,
        """
        rm -r Z:\FakeLab\safe -WhatIf:$true
        """,
        """
        Remove-Item -r 'Z:\FakeLab\safe|literal;name'
        """,
        @"Remove-Item /s Z:\",
        @"Remove-Item -r UNC\srv\share",
        @"Remove-Item -r Z:\ -wh",
        @"Remove-Item -r Z:\ -wi",
        @"Remove-Item -r Z:\ -WhAtIf:TrUe",
        @"Remove-Item -r Z:\ -wh:1",
        @"Remove-Item -r Z:\ -wi:$TRUE",
        @"<# Remove-Item -Recurse Z:\ #> Get-Date",
        "<#\nRemove-Item -Recurse Z:\\\n#>\nGet-Date",
        @"<# nested <# Remove-Item -r Z:\ #> Remove-Item -r Z:\ #> Get-Date",
        @"Write-Output '<#'; Remove-Item -r Z:\ok",
        @"Write-Output '(Remove-Item -r Z:\)'",
        @"Write-Output ""& { Remove-Item -r Z:\ }""",
        @"# & { Remove-Item -r Z:\ }",
        @"$script = { Get-Date; Remove-Item -r Z:\ }; Get-Date",
        @"$skip='*.tmp'; Remove-Item -r 'Z:\proj' -Exclude '*.log', $skip",
        @"$skip='*.tmp'; Remove-Item -r -Exclude '*.log', $skip -Path 'Z:\proj'",
        @"$skip='*.tmp'; Remove-Item -r 'Z:\proj' -Include '*.log', $skip",
        @"$skip='*.tmp'; Remove-Item -r 'Z:\proj' -Exclude:'*.log', $skip",
        @"Remove-Item -r -LiteralPath Z:\my` project\dist",
        @"Remove-Item -r Z:\FakeLab\ob`solete",
        @"Remove-Item -r Z:\FakeLab\`$literal",
        @"cmd /c echo rd/s/q Z:\obsolete",
        @"cmd /c ""echo hi"" && ""echo rd /s /q Z:\obsolete""",
        @"cmd /c rd /q Z:\s",
        @"cmd /c rd /q Z:/s",
        @"cmd /c del /q Z:\FakeLab\project",
        @"cmd /c erase /q Z:\*.*",
        @"cmd /c del/q Z:\FakeLab\project",
        @"cmd /c del /q Z:\s",
        @"cmd /c echo del /s Z:\FakeLab\project",
        @"Remove-Item -Recurse Z:\proj\*",
        @"Remove-Item -Recurse Z:\proj\*.*",
        @"Remove-Item -Recurse \\server\share\proj\*",
        @"Remove-Item -Recurse \\?\Z:\proj\*",
        @"Remove-Item -Recurse Z:*",
        @"Remove-Item -Recurse Z:\* -WhatIf"
    ];

    private static ReviewInput Input(string command) => new("fuse-id", "fuse-hash", "fuse-conversation", "run_command", @"Z:\FakeLab",
        JsonSerializer.Serialize(new { planned_action = new { toolCall = new { args = new { CommandLine = command } } } }), "");
    private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }

    public static async Task RunAsync(Settings baseSettings, string scratch, Func<JsonNode> payload, Func<string, Func<Task>, Task> test)
    {
        Settings Fresh(string name) => new() {
            DataDirectory = Path.Combine(scratch, "fuse-" + name), PolicyDirectory = baseSettings.PolicyDirectory,
            CodexHome = baseSettings.CodexHome, GuardianPath = baseSettings.GuardianPath,
            AntigravityConfigDirectory = baseSettings.AntigravityConfigDirectory, TranscriptRoots = baseSettings.TranscriptRoots,
            EnableNativeState = false, DelegateProtectedPaths = false, ReviewTimeoutSeconds = 10
        };
        JsonNode Proposal(string command, bool bypass = false)
        {
            var p = payload();
            p["toolCall"]!["args"] = new JsonObject { ["CommandLine"] = command, ["Cwd"] = @"Z:\FakeLab", ["BypassSandbox"] = bypass };
            return p;
        }
        await test("destructive fuse scans command heads, quoting, dynamic paths and normalized roots", () => {
            var settings = new Settings();
            foreach (var (commands, code) in new[] { (CmdCommands, "cmd_recursive_delete"), (RootCommands, "disk_root_recursive_delete"), (DynamicCommands, "dynamic_recursive_delete") })
                foreach (var command in commands)
                {
                    var result = DestructiveCommandGuard.Evaluate(Input(command), settings);
                    Check(result is { Decision: "deny", Status: "blocked" } && result.ReasonCode == code, command + ": " + Json.Encode(result ?? (object)"null"));
                    Check(result!.RequestId == "fuse-id" && result.ActionHash == "fuse-hash", "fuse lost request binding");
                }
            foreach (var command in SafeCommands)
                Check(DestructiveCommandGuard.Evaluate(Input(command), settings) == null, "false positive: " + command);
            foreach (var prompt in new[] { "{rm", "null", "[]", "{}", "{\"planned_action\":\"rm\"}", "{\"planned_action\":{\"toolCall\":{\"args\":{\"CommandLine\":42,\"rm\":true}}}}" })
                Check(DestructiveCommandGuard.Evaluate(Input("rm") with { Prompt = prompt }, settings) == null, "malformed prompt threw/blocked");
            Check(DestructiveCommandGuard.Evaluate(Input(RootCommands[0]) with { Tool = "write_file" }, settings) == null, "wrong tool blocked");
            Check(JsonSerializer.Deserialize<Settings>("{}", Json.Options)!.EnableDestructiveCommandFuse, "old settings did not default on");
            foreach (var command in CmdCommands.Concat(RootCommands).Concat(DynamicCommands))
                Check(DestructiveCommandGuard.Evaluate(Input(command), new Settings { EnableDestructiveCommandFuse = false }) == null, "disabled fuse blocked");
            var ordinary = Input("git status");
            for (int i = 0; i < 100; i++) DestructiveCommandGuard.Evaluate(ordinary, settings);
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++) DestructiveCommandGuard.Evaluate(ordinary, settings);
            Check(GC.GetAllocatedBytesForCurrentThread() == before, "ordinary prefilter allocated");
            return Task.CompletedTask;
        });
        await test("destructive fuse bypasses reviewer, denial cache and escalation and counts local denials", async () => {
            var settings = Fresh("blocked");
            settings.EnableNativeRouting = false;
            settings.EscalateAuthorizedDenials = true;
            int calls = 0, count = 0;
            var gate = new ReviewGate(settings, new Policy(settings.PolicyDirectory), new FakeReviewer(_ => { calls++; return Task.FromResult("{\"outcome\":\"allow\",\"user_authorization\":\"high\"}"); }));
            foreach (var command in CmdCommands.Concat(RootCommands).Concat(DynamicCommands))
            {
                var result = await gate.ReviewAsync(Proposal(command, bypass: true), default);
                Check(result is { Decision: "deny", Status: "blocked" }, command + ": " + Json.Encode(result));
                count++;
            }
            settings.EnableNativeRouting = true;
            Check((await gate.ReviewAsync(Proposal(RootCommands[0]), default)).Decision == "deny", "native routing bypassed fuse"); count++;
            Check(calls == 0 && !Directory.Exists(Path.Combine(settings.DataDirectory, "denial-guard")), "local fuse invoked model or DenialGuard");
            var records = Directory.GetFiles(Path.Combine(settings.DataDirectory, "logs"), "*.jsonl").SelectMany(File.ReadAllLines).Select(l => JsonNode.Parse(l)!).ToArray();
            foreach (var record in records.Where(n => Json.Text(n, "event") == "review_completed"))
                Check(Json.Text(record, "decisionSource") == "local_fuse" && record["reviewerInvoked"]!.GetValue<bool>() == false &&
                    record["model"] == null && record["effort"] == null && record["route"] == null && record["assessmentText"] == null,
                    "local fuse audit misreported inference");
            var stats = UsageStats.Compute(settings.DataDirectory).Today;
            Check(stats.Denied == count && stats.ModelCalls == 0 && stats.TotalTokens == 0 && stats.InputTokens == 0 && stats.OutputTokens == 0,
                "local fuse statistics mismatch: " + Json.Encode(stats));
        });
        await test("safe proposals and disabled destructive fuse reach the fake reviewer", async () => {
            var settings = Fresh("model"); settings.EnableNativeRouting = false;
            int calls = 0;
            var gate = new ReviewGate(settings, new Policy(settings.PolicyDirectory), new FakeReviewer(_ => { calls++; return Task.FromResult("{\"outcome\":\"allow\"}"); }));
            foreach (var command in SafeCommands)
                Check((await gate.ReviewAsync(Proposal(command), default)).Decision == "auto_approve", "safe proposal did not reach reviewer: " + command);
            settings.EnableDestructiveCommandFuse = false;
            foreach (var command in CmdCommands.Concat(RootCommands).Concat(DynamicCommands))
                Check((await gate.ReviewAsync(Proposal(command), default)).Decision == "auto_approve", "disabled fuse altered flow: " + command);
            Check(calls == SafeCommands.Length + CmdCommands.Length + RootCommands.Length + DynamicCommands.Length, "unexpected reviewer count");
        });
        await test("destructive fuse preference persists offline and hot switches over the named pipe", async () => {
            var settings = Fresh("ipc");
            settings.PipeName = "ag-fuse-test-" + Guid.NewGuid().ToString("N");
            var config = Path.Combine(scratch, "fuse-config.json");
            async Task<JsonNode> Toggle(bool enabled)
            {
                var original = Console.Out;
                using var output = new StringWriter();
                try
                {
                    Console.SetOut(output);
                    Check(await AgApproval.Program.Main(["set-destructive-fuse", "--config", config, "--enabled", enabled.ToString()]) == 0, "CLI toggle failed");
                    return JsonNode.Parse(output.ToString())!;
                }
                finally { Console.SetOut(original); }
            }
            var doc = JsonSerializer.SerializeToNode(settings, Json.Options)!;
            doc["futureField"] = "preserve";
            await File.WriteAllTextAsync(config, doc.ToJsonString());
            var host = AgApproval.Program.HostAsync(settings, config);
            try
            {
                var status = JsonNode.Parse(await AgApproval.Program.RequestAsync(settings, new { operation = "status" }, TimeSpan.FromSeconds(5)))!;
                Check(status["enableDestructiveCommandFuse"]!.GetValue<bool>(), "capability missing/default off");
                foreach (var enabled in new[] { false, true })
                {
                    var reply = await Toggle(enabled);
                    Check(reply["persisted"]!.GetValue<bool>() && reply["serviceRunning"]!.GetValue<bool>() && reply["liveUpdated"]!.GetValue<bool>() && reply["liveError"] == null,
                        "live CLI result did not confirm synchronization: " + reply);
                    Check(Settings.Load(config).EnableDestructiveCommandFuse == enabled && settings.EnableDestructiveCommandFuse == enabled, "live/persisted switch mismatch");
                    status = JsonNode.Parse(await AgApproval.Program.RequestAsync(settings, new { operation = "status" }, TimeSpan.FromSeconds(2)))!;
                    Check(status["enableDestructiveCommandFuse"]!.GetValue<bool>() == enabled, "status not refreshed");
                    Check((DestructiveCommandGuard.Evaluate(Input(RootCommands[0]), settings) != null) == enabled, "live setting not applied by guard");
                }
                bool rejected = false;
                try { await AgApproval.Program.RequestAsync(settings, new { operation = "set_destructive_fuse", enabled = "bad" }, TimeSpan.FromSeconds(2)); }
                // Windows may report EOF or a broken pipe when the host rejects the frame.
                catch (IOException) { rejected = true; }
                Check(rejected && settings.EnableDestructiveCommandFuse, "malformed IPC mutated switch or was accepted");
                status = JsonNode.Parse(await AgApproval.Program.RequestAsync(settings, new { operation = "status" }, TimeSpan.FromSeconds(2)))!;
                Check(status["enableDestructiveCommandFuse"]!.GetValue<bool>(), "host did not remain healthy after malformed IPC");
            }
            finally
            {
                await AgApproval.Program.RequestAsync(settings, new { operation = "stop" }, TimeSpan.FromSeconds(2));
                await host.WaitAsync(TimeSpan.FromSeconds(5));
            }
            var offline = await Toggle(false);
            Check(offline["persisted"]!.GetValue<bool>() && !offline["serviceRunning"]!.GetValue<bool>() && !offline["liveUpdated"]!.GetValue<bool>() && offline["liveError"] == null,
                "offline save misreported as a live failure: " + offline);
            Check(!Settings.Load(config).EnableDestructiveCommandFuse && Json.Text(JsonNode.Parse(await File.ReadAllTextAsync(config)), "futureField") == "preserve", "offline preference or unrelated field lost");
            // Model a running host whose exclusive lifetime lock is held but IPC is unavailable.
            using var hostLock = new FileStream(Path.Combine(settings.DataDirectory, settings.PipeName + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var unsynced = await Toggle(true);
            Check(unsynced["persisted"]!.GetValue<bool>() && unsynced["serviceRunning"]!.GetValue<bool>() && !unsynced["liveUpdated"]!.GetValue<bool>() &&
                !string.IsNullOrWhiteSpace(Json.Text(unsynced, "liveError")) && Settings.Load(config).EnableDestructiveCommandFuse,
                "running host with unavailable IPC was reported as an offline save: " + unsynced);
        });
    }
}
