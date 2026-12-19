using System.Diagnostics;
using System.IO.Enumeration;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgApproval;

public sealed record ReviewRoute(string Route, string RuleId, string Reason)
{
    public const string Version = "native-readonly-v2";
    public static ReviewRoute Model(string reason) => new("model", "model_fallback", reason);
    public static ReviewRoute Native(string id) => new("native", id, "Known bounded read-only operation; defer to native permissions without granting additional access.");
}

internal static class NativeApproval
{
    // Ask and Deny share scope matching. Ambiguous syntax can require approval,
    // but cannot establish a native denial that safely suppresses a prompt.
    internal static GateResponse? Handoff(string id, string hash, string tool, JsonObject args, string cwd, JsonNode permissions)
    {
        var grants = new List<JsonNode?> { permissions["global_settings"]?["permissionGrants"] };
        if (permissions["matching_projects"] is JsonArray projects)
            grants.AddRange(projects.Select(p => p?["settings"]?["permissionGrants"]));
        IEnumerable<string> Rules(string kind) => grants.SelectMany(g => (g?[kind] as JsonArray ?? []).Select(r => r!.GetValue<string>()));
        bool Matches(string rule, bool ambiguousMatches) => MatchesAction(rule, tool, args, cwd, ambiguousMatches);
        if (Rules("deny").Any(rule => Matches(rule, false))) return null;
        if (tool == "exit_plan_mode")
            return new("ask", "Native plan approval is required.", "denied", id, hash) { ReasonCode = "native_plan_approval" };
        var asks = Rules("ask").Where(rule => Matches(rule, true)).Distinct(StringComparer.Ordinal).ToArray();
        return asks.Length == 0 ? null : new("ask", "Matching native Ask rules: " + string.Join(", ", asks), "denied", id, hash) { ReasonCode = "native_ask_rule" };
    }

    internal static bool MatchesAction(string rule, string tool, JsonObject args, string cwd, bool ambiguousMatches)
    {
        rule = rule.Trim();
        bool isWriteTool = tool is ("write_file" or "edit_file" or "write_to_file" or "replace_file_content" or "multi_replace_file_content");
        bool ToolName(string name) => name == tool || (tool == "run_command" && name == "command") || (!ambiguousMatches && isWriteTool && name == "write_file");
        if (rule == "*" || ToolName(rule)) return true;
        int open = rule.IndexOf('(');
        if (open < 0) return rule.Contains(')') || rule.Length == 0 ? ambiguousMatches : false;
        if (!ToolName(rule[..open].Trim())) return false;
        int depth = 0;
        for (int i = open; i < rule.Length; i++) {
            if (rule[i] == '(') depth++;
            if (rule[i] == ')') depth--;
            if (depth < 0 || depth == 0 && i != rule.Length - 1) return ambiguousMatches;
        }
        if (depth != 0 || !rule.EndsWith(')')) return ambiguousMatches;
        var pattern = rule[(open + 1)..^1].Trim();
        if (pattern.Length == 0) return ambiguousMatches;
        if (pattern == "*") return true;
        if (tool == "run_command")
        {
            if (args["CommandLine"] is not JsonValue command || !command.TryGetValue<string>(out var text)) return ambiguousMatches;
            text = text.Trim();
            return FileSystemName.MatchesSimpleExpression(pattern, text, ignoreCase: true) ||
                pattern.IndexOfAny(['*', '?']) < 0 && text.StartsWith(pattern, StringComparison.OrdinalIgnoreCase) &&
                (text.Length == pattern.Length || char.IsWhiteSpace(text[pattern.Length]));
        }
        if (ambiguousMatches ? tool != "read_file" : !(tool == "read_file" || isWriteTool)) return ambiguousMatches;
        var target = Json.Text(args, "Path") ?? Json.Text(args, "AbsolutePath") ?? (isWriteTool ? Json.Text(args, "TargetFile") : null);
        if (target == null) return ambiguousMatches;
        static string Normalize(string value) => value.Replace('\\', '/').TrimEnd('/');
        pattern = Normalize(pattern);
        try {
            bool hasCwd = !string.IsNullOrEmpty(cwd);
            if (!hasCwd && !Path.IsPathFullyQualified(target)) return ambiguousMatches;
            target = hasCwd ? Path.GetFullPath(target, cwd) : Path.GetFullPath(target);
            if (pattern.IndexOfAny(['*', '?']) < 0 && (hasCwd || Path.IsPathFullyQualified(pattern))) {
                var directory = hasCwd ? Path.GetFullPath(pattern, cwd) : Path.GetFullPath(pattern);
                if (Directory.Exists(directory) && target.StartsWith(Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return true;
            }
            if (FileSystemName.MatchesSimpleExpression(pattern, Normalize(target), ignoreCase: true)) return true;
            var root = Path.GetPathRoot(target);
            var relative = hasCwd
                ? Normalize(Path.GetRelativePath(cwd, target))
                : Normalize(!string.IsNullOrEmpty(root) && target.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? target[root.Length..] : target);
            // Compare relative paths and each suffix at a path-segment boundary.
            // This covers scoped subtrees and basenames without substring matches.
            for (int start = 0; start < relative.Length;) {
                if (FileSystemName.MatchesSimpleExpression(pattern, relative.AsSpan(start), ignoreCase: true)) return true;
                int slash = relative.IndexOf('/', start);
                if (slash < 0) break;
                if (pattern.IndexOfAny(['/', '*', '?']) < 0 && pattern.AsSpan().Equals(relative.AsSpan(start, slash - start), StringComparison.OrdinalIgnoreCase)) return true;
                start = slash + 1;
            }
            return false;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException) { return ambiguousMatches; }
    }
}

public static class ReviewRouting
{
    public static Task<ReviewRoute> EvaluateAsync(ReviewInput input, Settings settings, CancellationToken ct)
    {
        var document=JsonNode.Parse(input.Prompt)!;
        var permissions=document["permission_context"]!;
        var planned=document["planned_action"]!;
        var args=planned["toolCall"]!["args"]!.AsObject();
        var workspaces=planned["workspacePaths"]!.AsArray().Select(p=>p!.GetValue<string>()).ToArray();
        return EvaluateRawAsync(input.Tool,input.Conversation,input.Cwd,workspaces,args,permissions,settings,ct);
    }

    public static async Task<ReviewRoute> EvaluateRawAsync(string tool,string conversation,string cwd,string[] workspaces,JsonObject args,JsonNode permissions,Settings settings,CancellationToken ct,bool allowOptionalDelegation=true)
    {
        if (!settings.EnableNativeRouting) return ReviewRoute.Model("Native routing disabled.");
        var global=permissions["global_settings"]!;
        var project=permissions["matching_projects"]!.AsArray();
        var configured=Json.Text(permissions,"configured_permission_preset");
        var sandbox=global["enableTerminalSandbox"]?.GetValue<bool>() == true;
        if(project.Count>1) return ReviewRoute.Model("Ambiguous native project scope.");
        if(project.Count==1 && project[0]?["settings"]?["enableTerminalSandbox"] is JsonValue sandboxOverride)
            sandbox=sandboxOverride.GetValue<bool>();
        if(args.ContainsKey("BypassSandbox") && (args["BypassSandbox"] is not JsonValue bypass || !bypass.TryGetValue<bool>(out var bypassValue)||bypassValue))
            return ReviewRoute.Model("Requested or ambiguous sandbox bypass.");
        if(allowOptionalDelegation && TryEvaluateMcpRoute(tool,args,settings,out var mcpRoute))
            return mcpRoute;
        if(allowOptionalDelegation && tool=="search_web" && settings.DelegateWebSearch)
        {
            if(args.Any(p=>p.Key is not ("query" or "domain"))||
                args["query"] is not JsonValue qv||!qv.TryGetValue<string>(out var query)||string.IsNullOrWhiteSpace(query)||query.Length>4000||
                (args.ContainsKey("domain")&&(args["domain"] is not JsonValue dv||!dv.TryGetValue<string>(out var domain)||domain.Length>512)))
                return ReviewRoute.Model("Unsupported search_web arguments.");
            return ReviewRoute.Native("web_search_delegation");
        }
        bool isDefaultPreset = configured == "AGENT_PERMISSION_PRESET_DEFAULT";
        bool isSupportedNativePreset = configured is "AGENT_PERMISSION_PRESET_DEFAULT" or "AGENT_PERMISSION_PRESET_AUTO";
        if(!isSupportedNativePreset) return ReviewRoute.Model("Native Default sandbox configuration is not established.");
        if(tool=="manage_task")
        {
            if(args.Count==1&&Json.Text(args,"Action")=="list")
                return ReviewRoute.Native("current_conversation_task_list");
            if(args.Any(p=>p.Key is not ("Action" or "TaskId")) || Json.Text(args,"Action")!="status")
                return ReviewRoute.Model("Task mutation or unsupported task arguments.");
            var target=Json.Text(args,"TaskId")??"";
            return Regex.IsMatch(target,"^"+Regex.Escape(conversation)+@"/task-[0-9]+$",RegexOptions.CultureInvariant)
                ? ReviewRoute.Native("current_conversation_task_status") : ReviewRoute.Model("Task does not belong to this conversation.");
        }
        if(tool=="manage_subagents")
        {
            return args.Count==1&&Json.Text(args,"Action")=="list"
                ? ReviewRoute.Native("current_conversation_subagent_list")
                : ReviewRoute.Model("Subagent mutation or unsupported arguments.");
        }
        if(tool=="list_plugin_accounts")
        {
            return args.Count==0
                ? ReviewRoute.Native("plugin_account_status_read")
                : ReviewRoute.Model("Unsupported plugin account arguments.");
        }
        if(tool=="enter_plan_mode")
        {
            return args.Count==0
                ? ReviewRoute.Native("current_conversation_enter_plan")
                : ReviewRoute.Model("Unsupported enter_plan_mode arguments.");
        }
        if(tool=="update_focus")
        {
            if(args.Count!=1||args["focus"] is not JsonValue fv||!fv.TryGetValue<string>(out var focus)||string.IsNullOrWhiteSpace(focus)||focus.Length>512)
                return ReviewRoute.Model("Invalid update_focus arguments.");
            return ReviewRoute.Native("current_conversation_update_focus");
        }
        if(tool=="update_steps")
        {
            if(args.Count!=1||args["steps"] is not JsonArray steps||steps.Count is <1 or >12)
                return ReviewRoute.Model("Unsupported update_steps contract.");
            foreach(var step in steps)
                if(step is not JsonObject s||s.Count!=2||s.Any(p=>p.Key is not ("title" or "status"))||
                    s["title"] is not JsonValue tv||!tv.TryGetValue<string>(out var title)||string.IsNullOrWhiteSpace(title)||title.Length>256||
                    s["status"] is not JsonValue sv||!sv.TryGetValue<string>(out var status)||
                    status is not ("pending" or "in_progress" or "done" or "skipped" or "failed"))
                    return ReviewRoute.Model("Invalid update_steps item.");
            return ReviewRoute.Native("current_conversation_update_steps");
        }
        if(tool=="exit_plan_mode")
        {
            if(args.Any(p=>p.Key!="plan")) return ReviewRoute.Model("Unsupported exit_plan_mode arguments.");
            if(args.ContainsKey("plan")&&(args["plan"] is not JsonValue pv||!pv.TryGetValue<string>(out var plan)||plan.Length>131072))
                return ReviewRoute.Model("Invalid exit_plan_mode plan payload.");
            return ReviewRoute.Native("current_conversation_exit_plan");
        }
        if(tool=="ask_question")
        {
            if(args.Count!=1||args["questions"] is not JsonArray questions||questions.Count is <1 or >5)
                return ReviewRoute.Model("Unsupported question contract.");
            foreach(var question in questions)
                if(question is not JsonObject q||q.Count is <2 or >3||q.Any(p=>p.Key is not ("question" or "options" or "is_multi_select"))||
                    q["question"] is not JsonValue text||!text.TryGetValue<string>(out var title)||string.IsNullOrWhiteSpace(title)||title.Length>4000||
                    (q.ContainsKey("is_multi_select")&&(q["is_multi_select"] is not JsonValue multi||!multi.TryGetValue<bool>(out _)))||
                    q["options"] is not JsonArray options||options.Count is <2 or >16||options.Any(o=>o is not JsonValue v||!v.TryGetValue<string>(out var s)||string.IsNullOrWhiteSpace(s)||s.Length>4000))
                    return ReviewRoute.Model("Invalid structured question parameters.");
            return ReviewRoute.Native("current_conversation_question");
        }
        if(tool=="read_file")
        {
            if(!sandbox) return ReviewRoute.Model("Native sandbox configuration is not established.");
            if(args.Any(p=>p.Key is not ("Path" or "AbsolutePath" or "StartLine" or "EndLine" or "ByteOffset")))
                return ReviewRoute.Model("Unsupported structured read arguments.");
            if(args.ContainsKey("ByteOffset")&&(args["ByteOffset"] is not JsonValue offset||!offset.TryGetValue<long>(out var value)||value is <0 or >1073741824))
                return ReviewRoute.Model("Invalid or unsupported ByteOffset.");
            foreach(var key in new[]{"StartLine","EndLine"})
                if(args.ContainsKey(key)&&(args[key] is not JsonValue n||!n.TryGetValue<int>(out var line)||line is <1 or >1000000))
                    return ReviewRoute.Model("Invalid or unsupported structured line range.");
            if(args["StartLine"]!=null&&args["EndLine"]!=null&&args["EndLine"]!.GetValue<int>()<args["StartLine"]!.GetValue<int>())
                return ReviewRoute.Model("Reversed structured line range.");
            if((args.ContainsKey("Path")?1:0)+(args.ContainsKey("AbsolutePath")?1:0)!=1)
                return ReviewRoute.Model("Ambiguous structured read target.");
            var target=Json.Text(args,"Path")??Json.Text(args,"AbsolutePath");
            if(target==null||!Path.IsPathFullyQualified(target)) return ReviewRoute.Model("Structured read must have an absolute target.");
            if(ScopedRead.IsSafe(target,cwd,workspaces,false,false))
                return ReviewRoute.Native("workspace_source_read");
            if(ScopedRead.IsSafeConversationArtifact(target,conversation,settings.TranscriptRoots,settings.TranscriptRootPatterns))
                return ReviewRoute.Native("conversation_artifact_read");
            if(ScopedRead.IsSafeSkillDoc(target))
                return ReviewRoute.Native("verified_skill_doc_read");
            return ReviewRoute.Model("Read target is outside the bounded source-file subset.");
        }
        if(tool is ("write_file" or "edit_file" or "write_to_file" or "replace_file_content" or "multi_replace_file_content"))
        {
            if(!allowOptionalDelegation || !settings.DelegateWorkspaceWrites)
                return ReviewRoute.Model("Tool has no deterministic read-only rule.");
            if(!sandbox)
                return ReviewRoute.Model("Native sandbox configuration is not established.");
            var targetKeys=new[]{"Path","AbsolutePath","TargetFile"}.Where(args.ContainsKey).ToArray();
            if(targetKeys.Length!=1)
                return ReviewRoute.Model("Ambiguous or missing structured write target.");
            var target=Json.Text(args,targetKeys[0]);
            if(target==null||!Path.IsPathFullyQualified(target))
                return ReviewRoute.Model("Structured write must have an absolute target.");
            return ScopedRead.IsSafeWorkspaceWrite(target,cwd,workspaces)
                ? ReviewRoute.Native("workspace_write_delegation")
                : ReviewRoute.Model("Write target is outside the safe workspace subset.");
        }
        if(tool!="run_command") return ReviewRoute.Model("Tool has no deterministic read-only rule.");
        if(!isDefaultPreset || !sandbox)
            return ReviewRoute.Model("Native Default sandbox configuration is not established.");
        if(allowOptionalDelegation && settings.DelegateSandboxedCommands && TryEvaluateSandboxedCommand(args,cwd,workspaces))
            return ReviewRoute.Native("sandboxed_command_delegation");
        if(args.Any(p=>p.Key is not ("CommandLine" or "Cwd" or "cwd" or "WaitMsBeforeAsync" or "toolSummary" or "BypassSandbox")))
            return ReviewRoute.Model("Unsupported command execution arguments.");
        var command=Json.Text(args,"CommandLine")??"";
        if(!Regex.IsMatch(command,@"^\s*(Get-ChildItem|Get-Content|Select-String)(\s|$)",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant))
            return ReviewRoute.Model("Interpreter, arbitrary executable or unsupported command.");
        var parsed=await ParseAsync(command,ct);
        if(parsed?["valid"]?.GetValue<bool>()!=true) return ReviewRoute.Model("Full PowerShell syntax is unavailable or outside the literal subset.");
        var commands=parsed["commands"]!.AsArray();
        if(commands.Count is <1 or >2) return ReviewRoute.Model("Unsupported command pipeline.");
        if(!ValidateSource(commands[0]!,cwd,workspaces)) return ReviewRoute.Model("Source command options or paths are not covered.");
        if(commands.Count==2 && !ValidateSelect(commands[1]!)) return ReviewRoute.Model("Pipeline tail is not a bounded read-only projection.");
        return ReviewRoute.Native("literal_workspace_read_command");
    }

    private static bool TryEvaluateMcpRoute(string tool, JsonObject args, Settings settings, out ReviewRoute route)
    {
        route = null!;
        bool isEagerMcp = tool.StartsWith("mcp_", StringComparison.Ordinal) && tool.Length > 4;
        string? serverName = null;
        string? mcpToolName = null;
        if (!isEagerMcp)
        {
            if (tool == "call_mcp_tool")
            {
                serverName = Json.Text(args, "ServerName")?.Trim();
                mcpToolName = Json.Text(args, "ToolName")?.Trim();
                if (string.IsNullOrWhiteSpace(serverName) || string.IsNullOrWhiteSpace(mcpToolName))
                    return false;
            }
            else if (tool is "list_resources" or "read_resource")
            {
                serverName = Json.Text(args, "ServerName")?.Trim();
                if (string.IsNullOrWhiteSpace(serverName))
                    return false;
                mcpToolName = tool;
            }
            else
            {
                return false;
            }
        }
        if (settings.BypassMcpReview)
        {
            route = ReviewRoute.Native("mcp_bypass_all");
            return true;
        }
        var allowlist = settings.McpAllowlist;
        if (allowlist == null || allowlist.Length == 0)
            return false;
        foreach (var rawPattern in allowlist)
        {
            var pattern = rawPattern?.Trim();
            if (!Settings.IsValidMcpPattern(pattern)) continue;
            if (MatchesMcpPattern(pattern!, tool, isEagerMcp, serverName, mcpToolName))
            {
                route = ReviewRoute.Native("mcp_allowlist");
                return true;
            }
        }
        return false;
    }

    internal static bool MatchesMcpPattern(string pattern, string tool, bool isEagerMcp, string? serverName, string? mcpToolName)
    {
        static bool MatchExpr(string expr, string value) =>
            expr.IndexOfAny(['*', '?']) >= 0
                ? FileSystemName.MatchesSimpleExpression(expr, value, ignoreCase: true)
                : string.Equals(expr, value, StringComparison.OrdinalIgnoreCase);

        // Flat identifiers have no reliable server/tool separator.
        if (isEagerMcp)
            return pattern.StartsWith("mcp_", StringComparison.OrdinalIgnoreCase) && MatchExpr(pattern, tool);
        int slash = pattern.IndexOf('/');
        if (slash >= 0)
            return MatchExpr(pattern[..slash], serverName!) && MatchExpr(pattern[(slash+1)..], mcpToolName!);
        if (pattern.StartsWith("mcp_", StringComparison.OrdinalIgnoreCase)) return false;
        return MatchExpr(pattern, serverName!);
    }

    private static bool TryEvaluateSandboxedCommand(JsonObject args, string cwd, string[] workspaces)
    {
        if (args.Any(p => p.Key is not ("CommandLine" or "Cwd" or "cwd" or "WaitMsBeforeAsync" or "NotificationTimeoutSeconds" or "IsDaemon" or "toolSummary" or "BypassSandbox")))
            return false;
        if (args.ContainsKey("IsDaemon") && (args["IsDaemon"] is not JsonValue daemon || !daemon.TryGetValue<bool>(out var isDaemon) || isDaemon))
            return false;
        if (args["CommandLine"] is not JsonValue cmdVal || !cmdVal.TryGetValue<string>(out var cmd) || string.IsNullOrWhiteSpace(cmd))
            return false;
        return ScopedRead.IsSafeWorkspaceDirectory(cwd, workspaces);
    }

    private static bool Arguments(JsonNode command,HashSet<string> allowed,HashSet<string> switches,
        out Dictionary<string,List<string>> values)
    {
        values=new(StringComparer.OrdinalIgnoreCase);string current="positional";
        foreach(var token in command["arguments"]!.AsArray())
        {
            var parameter=Json.Text(token,"parameter");
            if(parameter!=null)
            {
                if(!allowed.Contains(parameter)||values.ContainsKey(parameter)) return false;
                if(current!="positional"&&!switches.Contains(current)&&values[current].Count==0) return false;
                current=parameter;values[current]=new();
            }
            else
            {
                if(switches.Contains(current)) return false;
                if(!values.ContainsKey(current))values[current]=new();
                values[current].AddRange(token!["values"]!.AsArray().Select(v=>v!.GetValue<string>()));
            }
        }
        return values.All(p=>p.Value.Count>0||switches.Contains(p.Key));
    }
    private static HashSet<string> Names(params string[] values)=>new(values,StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> SafeErrorActions=Names("SilentlyContinue","Ignore","Stop","Continue");
    private static readonly HashSet<string> SafeEncodings=Names("utf8","utf8NoBOM","unicode","ascii","default");
    private static readonly Regex SafePropertyName=new(@"^[A-Za-z][A-Za-z0-9_]{0,63}$",RegexOptions.CultureInvariant);
    private static bool ValidateSource(JsonNode command,string cwd,string[] roots)
    {
        var name=Json.Text(command,"name");
        bool list=string.Equals(name,"Get-ChildItem",StringComparison.OrdinalIgnoreCase);
        bool content=string.Equals(name,"Get-Content",StringComparison.OrdinalIgnoreCase);
        bool search=string.Equals(name,"Select-String",StringComparison.OrdinalIgnoreCase);
        if(!list&&!content&&!search)return false;
        var flags=list?Names("Recurse","File","Directory","Name")
            :search?Names("SimpleMatch","CaseSensitive","List","NotMatch")
            :Names("Raw");
        var allowed=Names("Path","LiteralPath","ErrorAction");
        if(list)allowed.UnionWith(Names("Recurse","File","Directory","Name","Depth","Filter"));
        if(search)allowed.UnionWith(Names("Pattern","SimpleMatch","CaseSensitive","List","NotMatch","Context","Encoding"));
        if(content)allowed.UnionWith(Names("Raw","TotalCount","Tail","Encoding"));
        if(!Arguments(command,allowed,flags,out var values))return false;
        if(values.ContainsKey("Path")&&values.ContainsKey("LiteralPath"))return false;
        if(values.ContainsKey("positional")&&(search||values.ContainsKey("Path")||values.ContainsKey("LiteralPath")))return false;
        if(search&&(!values.TryGetValue("Pattern",out var patterns)||patterns.Count==0))return false;
        if(values.TryGetValue("ErrorAction",out var ea)&&(ea.Count!=1||!SafeErrorActions.Contains(ea[0])))return false;
        if(values.TryGetValue("Encoding",out var enc)&&(enc.Count!=1||!SafeEncodings.Contains(enc[0])))return false;
        if(values.TryGetValue("Depth",out var depth)&&(depth.Count!=1||!int.TryParse(depth[0],out int d)||d is <0 or >32))return false;
        if(values.TryGetValue("Filter",out var filter)&&(filter.Count!=1||string.IsNullOrWhiteSpace(filter[0])||filter[0].Length>256||filter[0].IndexOfAny(['\\','/',':','$','`','[',']'])>=0))return false;
        if(values.TryGetValue("Context",out var ctx)&&(ctx.Count is <1 or >2||ctx.Any(c=>!int.TryParse(c,out int cn)||cn is <0 or >20)))return false;
        foreach(var count in new[]{"TotalCount","Tail"})
            if(values.TryGetValue(count,out var numbers)&&(numbers.Count!=1||!int.TryParse(numbers[0],out int n)||n is <1 or >10000))return false;
        var targets=values.GetValueOrDefault("LiteralPath")??values.GetValueOrDefault("Path")??values.GetValueOrDefault("positional");
        if(targets==null){if(!list)return false;targets=new(){cwd};}
        bool allowGlob=!values.ContainsKey("LiteralPath");
        bool recurse=list&&values.ContainsKey("Recurse");
        return targets.Count is >0 and <=16 && targets.All(p=>ScopedRead.IsSafe(p,cwd,roots,allowGlob,list)&&(!recurse||ScopedRead.IsSafeRecursiveListing(p,cwd,roots,allowGlob)));
    }
    private static bool ValidateSelect(JsonNode command)
    {
        var name=Json.Text(command,"name");
        if(string.Equals(name,"Measure-Object",StringComparison.OrdinalIgnoreCase))
            return Arguments(command,Names("Line","Word","Character"),Names("Line","Word","Character"),out _);
        if(!string.Equals(name,"Select-Object",StringComparison.OrdinalIgnoreCase)) return false;
        if(!Arguments(command,Names("First","Last","Skip","Unique","Property","ExpandProperty"),Names("Unique"),out var values)||values.Count==0)
            return false;
        if(values.ContainsKey("Property")&&values.ContainsKey("positional")) return false;
        if(values.ContainsKey("ExpandProperty")&&(values.ContainsKey("Property")||values.ContainsKey("positional"))) return false;
        foreach(var bound in new[]{"First","Last"})
            if(values.TryGetValue(bound,out var count)&&(count.Count!=1||!int.TryParse(count[0],out var n)||n is <1 or >5000)) return false;
        if(values.TryGetValue("Skip",out var skip)&&(skip.Count!=1||!int.TryParse(skip[0],out var s)||s is <0 or >100000)) return false;
        if(values.TryGetValue("ExpandProperty",out var expand)&&(expand.Count!=1||!SafePropertyName.IsMatch(expand[0]))) return false;
        var props=values.GetValueOrDefault("Property")??values.GetValueOrDefault("positional");
        if(props!=null&&(props.Count is <1 or >16||props.Any(p=>!SafePropertyName.IsMatch(p)))) return false;
        return true;
    }

    private static readonly SemaphoreSlim ParserLock=new(1);
    private static Process? ParserProcess;
    private static string? CachedParserScript;
    static ReviewRouting() => AppDomain.CurrentDomain.ProcessExit += (_, _) => TryStopParser();

    private static async Task<JsonNode?> ParseAsync(string command,CancellationToken ct)
    {
        if(!OperatingSystem.IsWindows())return null;
        var executable=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),"WindowsPowerShell","v1.0","powershell.exe");
        if(!File.Exists(executable))return null;
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(TimeSpan.FromSeconds(5));
        await ParserLock.WaitAsync(deadline.Token);
        try
        {
            if(CachedParserScript==null)
            {
                using var resource=typeof(ReviewRouting).Assembly.GetManifestResourceStream("AgApproval.Parse-ReadOnlyCommand.ps1")!;
                using var reader=new StreamReader(resource);
                CachedParserScript=await reader.ReadToEndAsync(deadline.Token);
            }
            if(ParserProcess is null or {HasExited:true})
            {
                TryStopParser();
                var start=new ProcessStartInfo(executable){UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,
                    RedirectStandardOutput=true,RedirectStandardError=true,StandardInputEncoding=new UTF8Encoding(false),StandardOutputEncoding=Encoding.UTF8};
                start.Environment["AG_PERSISTENT_PARSER"]="1";
                foreach(var argument in new[]{"-NoLogo","-NoProfile","-NonInteractive","-EncodedCommand",Convert.ToBase64String(Encoding.Unicode.GetBytes(CachedParserScript))})
                    start.ArgumentList.Add(argument);
                ParserProcess=Process.Start(start);
                if(ParserProcess==null)return null;
                _=ParserProcess.StandardError.BaseStream.CopyToAsync(Stream.Null);
            }
            var encoded=Convert.ToBase64String(Encoding.UTF8.GetBytes(command));
            await ParserProcess.StandardInput.WriteLineAsync(encoded.AsMemory(),deadline.Token).WaitAsync(deadline.Token);
            await ParserProcess.StandardInput.FlushAsync(deadline.Token).WaitAsync(deadline.Token);
            var line=await Program.ReadLineAsync(ParserProcess.StandardOutput,65536,deadline.Token).WaitAsync(deadline.Token);
            return JsonNode.Parse(line);
        }
        catch(Exception e)when(e is IOException or InvalidOperationException or OperationCanceledException or System.ComponentModel.Win32Exception or System.Text.Json.JsonException or InvalidDataException)
        {
            TryStopParser();
            return null;
        }
        finally
        {
            ParserLock.Release();
        }
    }

    private static void TryStopParser()
    {
        if(ParserProcess==null)return;
        try{if(!ParserProcess.HasExited)ParserProcess.Kill(true);}catch(Exception e)when(e is InvalidOperationException or System.ComponentModel.Win32Exception){}
        try{ParserProcess.Dispose();}catch{}
        ParserProcess=null;
    }
}

public static class ScopedRead
{
    private static readonly HashSet<string> Extensions=new(StringComparer.OrdinalIgnoreCase){
        ".txt",".md",".js",".cjs",".mjs",".ts",".tsx",".jsx",".json",".cs",".csproj",".sln",".slnx",".props",".targets",
        ".ps1",".psm1",".psd1",".py",".rs",".go",".java",".kt",".kts",".swift",".c",".cc",".cpp",".h",".hpp",
        ".sh",".bash",".bat",".cmd",".css",".scss",".sass",".less",".html",".vue",".svelte",".astro",
        ".csv",".yaml",".yml",".toml",".xml",".sql",".graphql",".gql",".proto",".svg",".patch",".diff"
    };
    private static readonly HashSet<string> ArtifactTextExtensions=new(Extensions,StringComparer.OrdinalIgnoreCase){".log",".out",".err"};
    private static readonly HashSet<string> SafeDotSegments=new(StringComparer.OrdinalIgnoreCase){
        ".agent",".agents",".github",".devcontainer",
        ".gitignore",".gitattributes",".editorconfig",".prettierrc",".eslintrc",".prettierignore",".eslintignore"
    };
    public static bool IsSafe(string target,string cwd,string[] roots,bool allowGlob,bool listing)
    {
        try
        {
            if(roots.Length==0||string.IsNullOrEmpty(cwd))return false;
            if(string.IsNullOrWhiteSpace(target)||target.StartsWith('~')||target.StartsWith(@"\\")||target.Contains('[')||target.Contains(']')||target.Contains('`')||target.Contains('$'))return false;
            if(Regex.IsMatch(target,@"^[A-Za-z]:[^\\/]"))return false;
            var full=Path.GetFullPath(target,cwd);
            if(full[Path.GetPathRoot(full)!.Length..].Contains(':'))return false;
            var root=roots.Select(Path.GetFullPath).FirstOrDefault(r=>Inside(full,r));
            if(root==null||!Inside(Path.GetFullPath(cwd),root)||!CleanExisting(Path.GetFullPath(cwd)))return false;
            var relative=Path.GetRelativePath(root,full);
            var parts=relative.Split(new[]{'\\','/'},StringSplitOptions.RemoveEmptyEntries);
            if(parts.Any(Sensitive)||!CleanExisting(root))return false;
            if(!allowGlob&&parts.Any(p=>p.Contains('*')||p.Contains('?')))return false;
            var current=new List<string>{root};int scanned=0;
            for(int index=0;index<parts.Length;index++)
            {
                var part=parts[index];bool last=index==parts.Length-1;
                if(part==".")continue;
                var next=new List<string>();
                foreach(var parent in current)
                {
                    if(!Directory.Exists(parent))return false;
                    if(part.Contains('*')||part.Contains('?'))
                    {
                        foreach(var entry in Directory.EnumerateFileSystemEntries(parent))
                        {
                            if(++scanned>4096)return false;
                            if(!FileSystemName.MatchesSimpleExpression(part,Path.GetFileName(entry),true))continue;
                            if(!last&&!Directory.Exists(entry))continue;
                            if(Sensitive(Path.GetFileName(entry))||!CleanExisting(entry))return false;
                            next.Add(entry);
                        }
                    }
                    else
                    {
                        var entry=Path.Combine(parent,part);if(!CleanExisting(entry))return false;next.Add(entry);
                    }
                }
                if(next.Count==0)return false;current=next;
            }
            return current.Count>0&&current.All(p=>listing?(File.Exists(p)||Directory.Exists(p)):File.Exists(p)&&Extensions.Contains(Path.GetExtension(p)));
        }
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException){return false;}
    }
    public static bool IsSafeRecursiveListing(string target,string cwd,string[] roots,bool allowGlob)
    {
        try
        {
            if(roots.Length==0||string.IsNullOrEmpty(cwd))return false;
            var full=Path.GetFullPath(target,cwd);
            var root=roots.Select(Path.GetFullPath).FirstOrDefault(r=>Inside(full,r));
            if(root==null)return false;
            var startDir=allowGlob&&(full.Contains('*')||full.Contains('?'))?Path.GetDirectoryName(full):Directory.Exists(full)?full:Path.GetDirectoryName(full);
            if(startDir==null||!Inside(startDir,root)||!Directory.Exists(startDir)||!CleanExisting(startDir))return false;
            var queue=new Queue<string>();queue.Enqueue(startDir);int visited=0;
            while(queue.TryDequeue(out var dir))
            {
                if(++visited>4096)return false;
                foreach(var sub in Directory.EnumerateDirectories(dir))
                {
                    if((File.GetAttributes(sub)&FileAttributes.ReparsePoint)!=0)return false;
                    queue.Enqueue(sub);
                }
            }
            return true;
        }
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException){return false;}
    }
    public static bool IsSafeConversationArtifact(string target,string conversationId,string[]? transcriptRoots,string[]? transcriptRootPatterns=null)
    {
        try
        {
            if(!Guid.TryParse(conversationId,out _)||((transcriptRoots==null||transcriptRoots.Length==0)&&(transcriptRootPatterns==null||transcriptRootPatterns.Length==0)))return false;
            if(string.IsNullOrWhiteSpace(target)||!Path.IsPathFullyQualified(target)||target.StartsWith(@"\\")||target.Contains('[')||target.Contains(']')||target.Contains('`')||target.Contains('$')||target.Contains('*')||target.Contains('?'))return false;
            var full=Path.GetFullPath(target);
            if(full[Path.GetPathRoot(full)!.Length..].Contains(':'))return false;
            var convRoot=ConversationRoots.ResolveConversationRoot(target,conversationId,transcriptRoots,transcriptRootPatterns);
            if(convRoot==null||!Directory.Exists(convRoot)||!File.Exists(full)||!CleanExisting(full))return false;
            var relative=Path.GetRelativePath(convRoot,full);
            var parts=relative.Split(new[]{'\\','/'},StringSplitOptions.RemoveEmptyEntries);
            var ext=Path.GetExtension(full);
            if(parts.Length>=2&&parts[0].Equals("scratch",StringComparison.OrdinalIgnoreCase))
                return !parts.Skip(1).Any(Sensitive)&&ArtifactTextExtensions.Contains(ext);
            if(parts.Length==4&&parts[0].Equals(".system_generated",StringComparison.OrdinalIgnoreCase)&&parts[1].Equals("steps",StringComparison.OrdinalIgnoreCase)&&Regex.IsMatch(parts[2],"^[0-9]+$",RegexOptions.CultureInvariant))
                return !Sensitive(parts[3])&&ArtifactTextExtensions.Contains(ext);
            if(parts.Length==3&&parts[0].Equals(".system_generated",StringComparison.OrdinalIgnoreCase)&&parts[1].Equals("tasks",StringComparison.OrdinalIgnoreCase))
                return !Sensitive(parts[2])&&ext.ToLowerInvariant() is (".log" or ".txt");
            return false;
        }
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException){return false;}
    }
    public static bool IsSafeSkillDoc(string target)
    {
        try
        {
            if(string.IsNullOrWhiteSpace(target)||!Path.IsPathFullyQualified(target)||target.StartsWith(@"\\")||target.Contains('[')||target.Contains(']')||target.Contains('`')||target.Contains('$'))return false;
            var full=Path.GetFullPath(target);
            if(full[Path.GetPathRoot(full)!.Length..].Contains(':'))return false;
            var profile=Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if(string.IsNullOrWhiteSpace(profile))return false;
            var skillRoots=new[]{
                Path.GetFullPath(Path.Combine(profile,".gemini","antigravity","builtin","skills")),
                Path.GetFullPath(Path.Combine(profile,".gemini","config","skills"))
            };
            var matchedRoot=skillRoots.FirstOrDefault(r=>Directory.Exists(r)&&Inside(full,r));
            if(matchedRoot==null||!File.Exists(full)||!CleanExisting(full))return false;
            var relative=Path.GetRelativePath(matchedRoot,full);
            var parts=relative.Split(new[]{'\\','/'},StringSplitOptions.RemoveEmptyEntries);
            if(parts.Length==0||parts.Any(Sensitive))return false;
            return Path.GetExtension(full).ToLowerInvariant() is (".md" or ".txt" or ".json");
        }
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException){return false;}
    }
    public static bool IsSafeWorkspaceDirectory(string cwd,string[] roots)
    {
        try
        {
            if(roots.Length==0||string.IsNullOrWhiteSpace(cwd)||!Path.IsPathFullyQualified(cwd))return false;
            var full=Path.GetFullPath(cwd);
            var root=roots.Select(Path.GetFullPath).FirstOrDefault(r=>Inside(full,r));
            if(root==null||!Directory.Exists(full)||!CleanExisting(root)||!CleanExisting(full))return false;
            var relative=Path.GetRelativePath(root,full);
            if(relative==".")return true;
            var parts=relative.Split(new[]{'\\','/'},StringSplitOptions.RemoveEmptyEntries);
            return !parts.Any(part=>part.StartsWith('.')||Sensitive(part));
        }
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException){return false;}
    }
    public static bool IsSafeWorkspaceWrite(string target,string cwd,string[] roots)
    {
        try
        {
            if(roots.Length==0||string.IsNullOrEmpty(cwd))return false;
            if(string.IsNullOrWhiteSpace(target)||!Path.IsPathFullyQualified(target)||target.StartsWith('~')||target.StartsWith(@"\\")||target.Contains('[')||target.Contains(']')||target.Contains('`')||target.Contains('$')||target.Contains('*')||target.Contains('?'))return false;
            var full=Path.GetFullPath(target);
            if(full[Path.GetPathRoot(full)!.Length..].Contains(':'))return false;
            var root=roots.Select(Path.GetFullPath).FirstOrDefault(r=>Inside(full,r));
            if(root==null||string.Equals(Path.TrimEndingDirectorySeparator(full),Path.TrimEndingDirectorySeparator(root),StringComparison.OrdinalIgnoreCase))return false;
            if(!Inside(Path.GetFullPath(cwd),root)||!CleanExisting(Path.GetFullPath(cwd))||!CleanExisting(root))return false;
            var relative=Path.GetRelativePath(root,full);
            var parts=relative.Split(new[]{'\\','/'},StringSplitOptions.RemoveEmptyEntries);
            if(parts.Length==0||parts.Any(part=>part.StartsWith('.')||Sensitive(part)))return false;
            if(parts[^1].Equals("AGENTS.md",StringComparison.OrdinalIgnoreCase)||
               parts[^1].Equals("AGENTS.override.md",StringComparison.OrdinalIgnoreCase))return false;
            // Verify every existing ancestor (and the target itself if present) has no reparse points.
            string? check=full;
            while(check!=null&&!File.Exists(check)&&!Directory.Exists(check))
                check=Path.GetDirectoryName(check);
            return check!=null&&Inside(check,root)&&CleanExisting(check);
        }
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException){return false;}
    }
    private static bool Inside(string path,string root)=>string.Equals(Path.TrimEndingDirectorySeparator(path),Path.TrimEndingDirectorySeparator(root),StringComparison.OrdinalIgnoreCase)
        ||path.StartsWith(Path.TrimEndingDirectorySeparator(root)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase);
    private static bool CleanExisting(string path)
    {
        for(string? p=path;p!=null;p=Path.GetDirectoryName(p))
            if((File.GetAttributes(p)&FileAttributes.ReparsePoint)!=0)return false;
        return true;
    }
    internal static bool Sensitive(string part)=>part!="."&&(part==".."||part.EndsWith('.')||part.EndsWith(' ')||(part.StartsWith('.')&&!SafeDotSegments.Contains(part))
        ||Regex.IsMatch(part,@"(?i)(secret|credential|password|private.?key|token|^id_[a-z0-9]+$|\.(pem|pfx|key|p12)$|^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(\.|$))",RegexOptions.CultureInvariant));
}
