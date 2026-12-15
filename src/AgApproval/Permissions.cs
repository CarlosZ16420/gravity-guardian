using System.Text.Json.Nodes;

namespace AgApproval;

public static class PermissionSnapshot
{
    private static readonly string[] SettingKeys = ["permissionPreset", "enableTerminalSandbox", "autoExecutionPolicy", "nonWorkspaceFileAccessPolicy"];
    public static JsonObject Read(Settings settings, JsonArray workspaces)
    {
        var config = Path.Combine(settings.AntigravityConfigDirectory, "config.json");
        var raw = ReadConfig(config);
        bool userSettingsMissing = !raw.ContainsKey("userSettings");
        var user = userSettingsMissing
            ? new JsonObject()
            : raw["userSettings"] as JsonObject ?? throw new InvalidDataException("Unrecognized Antigravity settings schema");
        var global = SelectSettings(user);
        var ownedDelegated = ProtectedPathDelegation.ReadOwnedGrants(settings.DataDirectory);
        global["permissionGrants"] = Grants(user["globalPermissionGrants"], ownedDelegated);
        var sources = new JsonArray(new JsonObject
        {
            ["kind"] = userSettingsMissing ? "global_config_without_user_settings" : "global_config",
            ["path"] = config,
            ["sha256"] = Json.Hash(raw.ToJsonString())
        });
        var matches = new JsonArray();
        var projects = Path.Combine(settings.AntigravityConfigDirectory, "projects");
        if (Directory.Exists(projects))
        {
            foreach (var file in Directory.EnumerateFiles(projects, "*.json").OrderBy(p=>p,StringComparer.Ordinal))
            {
                JsonObject project;
                try { project=ReadConfig(file); }
                catch(Exception e) when(e is IOException or System.Text.Json.JsonException or InvalidDataException)
                {
                    // An unreadable registry entry is not evidence of a match. Retain it in audit provenance.
                    sources.Add(new JsonObject{["kind"]="unresolved_project_config",["path"]=file});
                    continue;
                }
                if(project["projectResources"] is not JsonObject resourceContainer||resourceContainer["resources"] is not JsonArray resources)continue;
                var folders = resources.OfType<JsonObject>().Select(r => FolderUri(r["folderUri"]) ??
                    (r["gitFolder"] is JsonObject git?FolderUri(git["folderUri"]):null)).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
                if (!workspaces.Any(w => folders.Any(f => SamePath(f, w!.GetValue<string>())))) continue;
                if(project["settings"] is { } configSettings&&configSettings is not JsonObject)throw new InvalidDataException("Unrecognized matching project settings");
                var selected = SelectSettings(project["settings"] as JsonObject ?? new JsonObject());
                selected["permissionGrants"] = Grants(project["permissionGrants"]?["permissionGrants"]);
                matches.Add(new JsonObject { ["id"] = Json.Text(project,"id"), ["workspaceFolders"] = new JsonArray(folders.Select(f=>(JsonNode?)JsonValue.Create(f)).ToArray()), ["settings"] = selected });
                sources.Add(new JsonObject { ["kind"] = "project_config", ["path"] = file, ["sha256"] = Json.Hash(project.ToJsonString()) });
            }
        }
        var preset = Json.Text(global,"permissionPreset");
        if (matches.Count == 1)
        {
            var projectPreset = Json.Text(matches[0]?["settings"],"permissionPreset");
            if (!string.IsNullOrEmpty(projectPreset) && !projectPreset.Contains("INHERIT",StringComparison.Ordinal)) preset=projectPreset;
        }
        var unknowns = new JsonArray("in-memory per-turn grants and caches", "actual operating-system sandbox availability", "final native permission-engine outcome", "scope changes internal to a tool after this hook");
        if (userSettingsMissing)
            unknowns.Add("global userSettings section absent from Antigravity config.json");
        return new JsonObject {
            ["snapshot_version"] = "1.0", ["sources"] = sources, ["global_settings"] = global,
            ["matching_projects"] = matches, ["configured_permission_preset"] = preset,
            ["mounted_workspace_paths"] = workspaces.DeepClone(),
            ["coverage"] = "persisted_configuration_and_hook_request",
            ["runtime_effective_scope_complete"] = false,
            ["unknowns"] = unknowns,
            ["precedence"] = "Antigravity explicit Deny > Ask > Allow; project preset may override global. These are observed settings, not proof of runtime access. Only the native engine grants access. Read the exact requested scope in the proposed tool call arguments."
        };
    }

    private static JsonObject ReadConfig(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Permission settings path is a reparse point");
        if (new FileInfo(path).Length > 1024*1024) throw new InvalidDataException("Permission settings exceed supported size");
        using var f = new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
        return JsonNode.Parse(f) as JsonObject ?? throw new InvalidDataException("Invalid Antigravity permissions file");
    }
    private static JsonObject SelectSettings(JsonObject source)
    {
        var result = new JsonObject();
        foreach(var key in SettingKeys) if(source[key] != null) result[key]=source[key]!.DeepClone();
        return result;
    }
    private static JsonObject Grants(JsonNode? source, HashSet<string>? excludeAllow = null)
    {
        var result = new JsonObject();
        foreach(var key in new[]{"allow","ask","deny"})
        {
            if(source?[key] is JsonArray array)
            {
                if(array.Any(v=>v is not JsonValue || !v.AsValue().TryGetValue<string>(out _))) throw new InvalidDataException("Unrecognized permission rule schema");
                var values = array.Select(v=>v!.GetValue<string>());
                if(key == "allow" && excludeAllow is { Count: > 0 })
                    values = values.Where(s => !excludeAllow.Contains(s));
                result[key]=new JsonArray(values.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(v=>(JsonNode?)JsonValue.Create(v)).ToArray());
            }
            else if(source?[key]!=null)throw new InvalidDataException("Unrecognized permission rule schema");
            else result[key]=new JsonArray();
        }
        return result;
    }
    private const int MaxProjectedAllowRules = 16;
    private const int MaxProjectedAllowRuleChars = 512;
    private const int MaxProjectedGuardRuleChars = 1024;

    public static JsonObject? ProjectForAction(JsonNode? permissions, string tool, JsonObject args, string cwd)
    {
        if (permissions is not JsonObject source) return permissions?.DeepClone() as JsonObject;
        var clone = source.DeepClone().AsObject();
        ProjectGrants(clone["global_settings"]?["permissionGrants"], tool, args, cwd);
        if (clone["matching_projects"] is JsonArray projects)
        {
            foreach (var project in projects)
                ProjectGrants(project?["settings"]?["permissionGrants"], tool, args, cwd);
        }
        return clone;
    }

    private static void ProjectGrants(JsonNode? grantsNode, string tool, JsonObject args, string cwd)
    {
        if (grantsNode is not JsonObject grantsObj) return;
        foreach (var kind in new[] { "deny", "ask" })
        {
            if (grantsObj[kind] is not JsonArray arr) continue;
            for (int i = 0; i < arr.Count; i++)
            {
                if (arr[i] is JsonValue v && v.TryGetValue<string>(out var text) && text.Length > MaxProjectedGuardRuleChars)
                    arr[i] = JsonValue.Create(text[..MaxProjectedGuardRuleChars] + "...[truncated]");
            }
        }
        if (grantsObj["allow"] is JsonArray allowArr)
        {
            int total = allowArr.Count;
            var kept = new JsonArray();
            foreach (var item in allowArr)
            {
                if (item is not JsonValue v || !v.TryGetValue<string>(out var rule)) continue;
                if (!NativeApproval.MatchesAction(rule, tool, args, cwd, ambiguousMatches: false)) continue;
                var bounded = rule.Length > MaxProjectedAllowRuleChars ? rule[..MaxProjectedAllowRuleChars] + "...[truncated]" : rule;
                kept.Add((JsonNode?)JsonValue.Create(bounded));
                if (kept.Count >= MaxProjectedAllowRules) break;
            }
            grantsObj["allow"] = kept;
            int omitted = total - kept.Count;
            if (omitted > 0) grantsObj["omitted_unrelated_allow_count"] = omitted;
            else grantsObj.Remove("omitted_unrelated_allow_count");
        }
    }

    private static string? FolderUri(JsonNode? value) => value is JsonValue scalar&&scalar.TryGetValue<string>(out var text)&&
        Uri.TryCreate(text,UriKind.Absolute,out var uri)&&uri.IsFile&&Path.IsPathFullyQualified(uri.LocalPath)?Path.GetFullPath(uri.LocalPath):null;
    private static bool SamePath(string a,string b) => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),StringComparison.OrdinalIgnoreCase);
}
