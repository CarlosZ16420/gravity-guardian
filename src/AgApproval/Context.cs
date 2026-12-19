using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgApproval;

public sealed record ReviewInput(string Id,string Hash,string Conversation,string Tool,string Cwd,string Prompt,string EvidenceHash)
{
    public ReviewerSelection? ReviewerSelection { get; init; }
    public string ActionFingerprint { get; init; } = "";
    public string AuthorizationRevision { get; init; } = "";
    public string EvidenceRevision => EvidenceHash;
    public string EnvironmentRevision { get; init; } = "";
    public string MaterialRevision { get; init; } = "";
    public string BindingHash { get; init; } = "";
    public string NativeSegment { get; init; } = "";
    public string[] AuthorizationSources { get; init; } = [];
    public JsonArray? NativeRecords { get; init; }
    public JsonArray? DelegationChain { get; init; }
    public JsonObject? NativeState { get; init; }
    public JsonArray? SourceUserRecords { get; init; }
    public int? ReviewBudgetMs { get; init; }
    public int StepIndex { get; init; }=-1;
}

public static class ReviewContext
{
    public static async Task<ReviewInput> BuildAsync(JsonNode payload,Settings settings,CancellationToken ct,string? requestId=null,string policyHash="",bool includeNativeState=true)
    {
        if(string.IsNullOrEmpty(policyHash))policyHash=new Policy(settings.PolicyDirectory).NativeHash;
        var call=payload["toolCall"] as JsonObject??throw new InvalidDataException("Missing toolCall");
        var tool=Json.Text(call,"name")??throw new InvalidDataException("Missing tool name");
        if(call["args"] is not JsonObject args)throw new InvalidDataException("Missing tool arguments");
        var conversation=Json.Text(payload,"conversationId")??throw new InvalidDataException("Missing conversationId");
        if(!Guid.TryParse(conversation,out _))throw new InvalidDataException("Invalid conversationId");
        var step=payload["stepIdx"]?.GetValue<int>()??throw new InvalidDataException("Missing stepIdx");
        if(step<0)throw new InvalidDataException("Invalid stepIdx");
        var path=Json.Text(payload,"transcriptPath")??throw new InvalidDataException("Missing transcriptPath");
        var convRoot=ConversationRoots.ValidateTranscriptPath(path,conversation,settings.TranscriptRoots,settings.TranscriptRootPatterns);
        var workspace=NormalizeWorkspaces(payload);
        var (cwd,workingDirectorySource)=ResolveWorkingDirectory(args,workspace);
        var action=new JsonObject{["toolCall"]=call.DeepClone(),["stepIdx"]=step,["conversationId"]=conversation,["workspacePaths"]=workspace.DeepClone(),["cwd"]=cwd,
            ["working_directory_source"]=workingDirectorySource};
        var actionHash=Json.Hash(action.ToJsonString());var fingerprint=Json.Hash(ReviewAdapter.Canonical(ReviewAdapter.ActionIdentity(action)));
        var unknownScope=new JsonObject();
        foreach(var pair in payload.AsObject().Where(p=>p.Key is not ("toolCall" or "stepIdx" or "conversationId" or "workspacePaths" or "transcriptPath" or "artifactDirectoryPath" or "lastUserInput" or "modelName")))unknownScope[pair.Key]=pair.Value?.DeepClone();
        fingerprint=Json.Hash(fingerprint+ReviewAdapter.Canonical(unknownScope));
        var permissions=PermissionSnapshot.Read(settings,workspace);var parsed=await NativeTranscript.ReadAsync(path,step,call,ct);
        if(parsed.Rows.Any(r=>r.IsUser&&r.Position>parsed.UserCutoff))throw new InvalidDataException("New user instructions follow this action; a current request is required");
        var users=new JsonArray();var evidence=new List<JsonObject>();
        foreach(var row in parsed.Rows.Where(r=>r.Position<=parsed.Cutoff))
        {
            if(!row.IsUser&&(parsed.ActiveNonUserPositions!=null?!parsed.ActiveNonUserPositions.Contains(row.Position):row.Segment!=parsed.Segment||row.Step>=step))continue;
            var record=new JsonObject{["record_id"]="native:"+row.Position,["step_index"]=row.Step,["source"]=Json.Text(row.Value,"source"),["type"]=Json.Text(row.Value,"type"),
                ["is_authenticated_user_input"]=row.IsUser,["role"]=row.IsUser?"user":Json.Text(row.Value,"type")=="PLANNER_RESPONSE"?"assistant":"unclassified_evidence",
                ["native_position"]=row.Position,["native_segment"]="segment:"+row.Segment,["created_at"]=row.Value["created_at"]?.DeepClone(),
                ["truncation"]=new JsonObject{["upstream_fields"]=row.Value["truncated_fields"]?.DeepClone()??new JsonArray(),["bridge_content_truncated"]=false}};
            foreach(var key in new[]{"content","tool_calls","truncated_fields","status","error"})if(row.Value[key]!=null)record[key]=row.Value[key]!.DeepClone();
            if(row.IsUser)
            {
                ReviewAdapter.SeparateNativeEnvelope(record);
                users.Add(record);
            }
            else evidence.Add(record);
        }
        var delegation=new JsonArray();
        if(users.Count==0)
        {
            await TryLoadParentUserInstructionsAsync(users,conversation,convRoot,parsed.Rows,settings,ct,delegation);
        }
        if(users.Count==0)throw new InvalidDataException("No authenticated user task in transcript");
        var modelUsers=new JsonArray(users.Select(u=>{
            var copy=u!.DeepClone().AsObject();
            copy.Remove("original_content");copy.Remove("host_metadata");
            return (JsonNode)copy;
        }).ToArray());
        var states=ReviewAdapter.FileStates(action,true,ConversationScratchRoot(path));var rules=ReadRules(workspace,cwd,args,states);
        var authorizationRevision=Json.Hash(ReviewAdapter.Canonical(new JsonArray(modelUsers.Select(r=>(JsonNode)new JsonObject{
            ["content"]=r!["content"]?.DeepClone(),["truncation"]=r["truncation"]?.DeepClone()}).ToArray())));
        var effectiveKnownPermissions=permissions.DeepClone().AsObject();effectiveKnownPermissions.Remove("sources");
        var environmentRevision=Json.Hash(ReviewAdapter.Canonical(new JsonObject{["workspaces"]=workspace.DeepClone(),["cwd"]=cwd,["permission_context"]=effectiveKnownPermissions}));
        var materialRevision=Json.Hash(ReviewAdapter.Canonical(new JsonObject{["action"]=fingerprint,["environment"]=environmentRevision,["rules"]=rules.DeepClone(),["files"]=states.DeepClone()}));
        if(delegation.Count>0)authorizationRevision=Json.Hash(authorizationRevision+ReviewAdapter.Canonical(delegation));
        var nativeRecords=new JsonArray((delegation.Count>0
            ? users.Concat(evidence.OrderBy(r=>r!["native_position"]!.GetValue<int>()))
            : users.Concat(evidence).OrderBy(r=>r!["native_position"]!.GetValue<int>())).Select(r=>r!.DeepClone()).ToArray());
        JsonObject? nativeState=null;
        if(includeNativeState&&settings.EnableNativeState)
        {
            try{nativeState=await AntigravityState.ReadAsync(settings,conversation,step,call,ct);}
            catch(NativeStateUnavailableException e)when(e.Code is ("state_not_ready" or "adapter_incompatible")){nativeState=null;}
        }
        // Native mode binds relevant source records, not unrelated later assistant appends.
        var sourceHash=Json.Hash(ReviewAdapter.Canonical(nativeRecords));
        var evidenceRevision=Json.Hash(sourceHash+ReviewAdapter.Canonical(effectiveKnownPermissions)+rules.ToJsonString()+states.ToJsonString()+parsed.Segment+parsed.Cutoff+(nativeState==null?"":ReviewAdapter.Canonical(nativeState)));
        var id=requestId??Guid.NewGuid().ToString("N");
        var binding=Json.Hash(ReviewAdapter.Canonical(new JsonObject{["request_id"]=id,["raw_request"]=payload.DeepClone(),["action"]=fingerprint,["authorization"]=authorizationRevision,["evidence"]=evidenceRevision,["policy"]=policyHash,["adapter"]=ReviewAdapter.Hash,["transport"]=ReviewAdapter.TransportVersion}));
        var doc=new JsonObject{["schema_version"]=ReviewAdapter.InputVersion,["request_id"]=id,["action_sha256"]=actionHash,["action_fingerprint"]=fingerprint,
            ["authorization_revision"]=authorizationRevision,["evidence_revision"]=evidenceRevision,["binding_hash"]=binding,["policy_hash"]=policyHash,
            ["adapter"]=new JsonObject{["version"]=ReviewAdapter.Version,["instruction_hash"]=ReviewAdapter.Hash,["transport_version"]=ReviewAdapter.TransportVersion,["source"]="plugin_fixed_adapter_not_user",["instructions"]=ReviewAdapter.Instructions},
            ["action_type"]=ReviewAdapter.Describe(tool),["user_instructions"]=modelUsers,["project_rules"]=rules,["permission_context"]=permissions,["referenced_file_states"]=states,
            ["native_binding"]=new JsonObject{["segment_id"]="segment:"+parsed.Segment,["cutoff_position"]=parsed.Cutoff,["binding_method"]=parsed.Method,["raw_transcript_sha256"]=parsed.RawHash},
            ["conversation_evidence"]=new JsonArray(),["transcript_omitted_records"]=0,["transcript_omitted_positions"]=new JsonArray(),["planned_action"]=action,["additional_hook_scope"]=unknownScope};
        var prompt=doc.ToJsonString(Json.PromptOptions);
        return new(id,actionHash,conversation,tool,cwd,prompt,evidenceRevision){ActionFingerprint=fingerprint,AuthorizationRevision=authorizationRevision,EnvironmentRevision=environmentRevision,
            MaterialRevision=materialRevision,BindingHash=binding,NativeSegment="segment:"+parsed.Segment,AuthorizationSources=users.Select(r=>Json.Text(r,"record_id")!).ToArray(),
            DelegationChain=delegation.Count>0?delegation:null,NativeRecords=nativeRecords,NativeState=nativeState,SourceUserRecords=users,StepIndex=step};
    }

    private static JsonArray ReadRules(JsonArray workspace,string cwd,JsonObject args,JsonArray states)
    {
        var result=new JsonArray();var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var root in workspace.Select(w=>Path.GetFullPath(w!.GetValue<string>())))
        {
            var targets=new List<string>();
            if(!string.IsNullOrEmpty(cwd))targets.Add(cwd);
            foreach(var state in states)
                if(Json.Text(state,"path") is string referenced&&Path.GetDirectoryName(referenced) is string parent)targets.Add(parent);
            foreach(var key in new[]{"Path","AbsolutePath","TargetFile"})if(Json.Text(args,key) is string p&&Path.IsPathFullyQualified(p))targets.Add(Path.GetDirectoryName(p)!);
            var directories=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(var target in targets)
                for(string? part=target;part!=null&&(part.Equals(root,StringComparison.OrdinalIgnoreCase)||part.StartsWith(Path.TrimEndingDirectorySeparator(root)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase));part=Path.GetDirectoryName(part))
                    directories.Add(part);
            foreach(var part in directories.OrderBy(d=>d.Length).ThenBy(d=>d,StringComparer.OrdinalIgnoreCase))
            {
                var localOverride=Path.Combine(part,"AGENTS.override.md");
                var file=File.Exists(localOverride)?localOverride:Path.Combine(part,"AGENTS.md");
                if(!seen.Add(file)||!File.Exists(file))continue;
                ValidateComponents(file);
                using var stream=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
                if(stream.Length>65536)throw new InvalidDataException("Project rules exceed budget");
                using var bytes=new MemoryStream();stream.CopyTo(bytes);var raw=bytes.ToArray();
                using var reader=new StreamReader(new MemoryStream(raw),new UTF8Encoding(false,true),true);var content=reader.ReadToEnd();
                result.Add(new JsonObject{["source"]="verified_workspace_file",["path"]=file,["scope"]=part,["sha256"]=Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(raw)),["content"]=content});
            }
        }
        return result;
    }
    // Called only after ValidateTranscriptPath establishes this conversation's ownership.
    private static string? ConversationScratchRoot(string validatedTranscriptPath)
    {
        var logs=Path.GetDirectoryName(Path.GetFullPath(validatedTranscriptPath))!;
        var conversationRoot=Path.GetFullPath(Path.Combine(logs,"..",".."));
        var scratch=Path.Combine(conversationRoot,"scratch");
        try
        {
            if(!Directory.Exists(scratch))return null;
            ValidateComponents(scratch);
            return scratch;
        }
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or InvalidDataException){return null;}
    }
    internal static JsonArray NormalizeWorkspaces(JsonNode payload)
    {
        if(!payload.AsObject().TryGetPropertyValue("workspacePaths",out var node))
            return new JsonArray();
        if(node is not JsonArray workspace)
            throw new InvalidDataException("Missing workspacePaths");
        if(workspace.Any(w=>w is not JsonValue||!w.AsValue().TryGetValue<string>(out var p)||!Path.IsPathFullyQualified(p)))
            throw new InvalidDataException("Workspace paths must be absolute strings");
        return workspace;
    }

    internal static (string Cwd,string Source) ResolveWorkingDirectory(JsonObject args,JsonArray workspace)
    {
        if(args.ContainsKey("Cwd")&&args.ContainsKey("cwd"))throw new InvalidDataException("Ambiguous working directory");
        var explicitCwd=Json.Text(args,"Cwd")??Json.Text(args,"cwd");
        if(explicitCwd==null&&(args.ContainsKey("Cwd")||args.ContainsKey("cwd")))throw new InvalidDataException("Missing absolute working directory");
        if(explicitCwd!=null)
        {
            if(!Path.IsPathFullyQualified(explicitCwd))
                throw new InvalidDataException("Missing absolute working directory");
            return (Path.GetFullPath(explicitCwd),"tool_arguments");
        }
        if(workspace.Count>0)
            return (Path.GetFullPath(workspace[0]!.GetValue<string>()),"first_mounted_workspace_fallback_not_runtime_verified");
        return ("","no_mounted_workspace");
    }

    private static readonly Regex SubagentParentSender=new(
        @"\A(?:The following is a <SYSTEM_MESSAGE> not actually sent by the user\.\r?\n\r?\n)?<SYSTEM_MESSAGE>\r?\n\[Message\] timestamp=(?<time>\S+) sender=(?<sender>[\da-fA-F-]{36}) priority=\S+ content=\S",
        RegexOptions.CultureInvariant);

    private static async Task TryLoadParentUserInstructionsAsync(
        JsonArray users,
        string conversation,
        string convRoot,
        List<NativeRow> initialRows,
        Settings settings,
        CancellationToken ct,JsonArray delegation)
    {
        const int maxAncestorDepth=4;
        var visited=new HashSet<string>(StringComparer.OrdinalIgnoreCase){conversation};
        var currentConvRoot=convRoot;
        var currentRows=initialRows;
        var cutoff=DateTimeOffset.MaxValue;
        for(int depth=0;depth<maxAncestorDepth;depth++)
        {
            if(currentRows.FirstOrDefault() is not {Step:0} init || currentRows.Skip(1).Any(r=>r.Step==0)
                ||Json.Text(init.Value,"source")!="SYSTEM"||Json.Text(init.Value,"type")!="SYSTEM_MESSAGE"
                ||init.Value["truncated_fields"] is JsonArray {Count:>0})return;
            var content=Json.Text(init.Value,"content")??"";
            var match=SubagentParentSender.Match(content);
            var parentId=match.Groups["sender"].Value;
            if(!match.Success||!content.TrimEnd().EndsWith("</SYSTEM_MESSAGE>",StringComparison.Ordinal)
                ||!Guid.TryParseExact(parentId,"D",out _)||!visited.Add(parentId)
                ||!DateTimeOffset.TryParse(match.Groups["time"].Value,out var sent)||sent>cutoff)return;
            cutoff=sent;
            delegation.Insert(0,content);
            var brainRoot=Path.GetDirectoryName(currentConvRoot);
            if(string.IsNullOrEmpty(brainRoot))return;
            var parentPath=Path.Combine(brainRoot,parentId,".system_generated","logs","transcript.jsonl");
            if(!File.Exists(parentPath))return;
            string parentConvRoot;
            try
            {
                parentConvRoot=ConversationRoots.ValidateTranscriptPath(parentPath,parentId,settings.TranscriptRoots,settings.TranscriptRootPatterns);
            }
            catch(InvalidDataException){return;}
            List<NativeRow> parentRows;
            try
            {
                parentRows=await NativeTranscript.ReadRowsAsync(parentPath,ct);
            }
            catch(Exception e)when(e is IOException or UnauthorizedAccessException or InvalidDataException){return;}
            // Never guess which turn delegated the task or silently drop a later revocation.
            if(parentRows.Any(r=>r.IsUser))
            {
                var row=parentRows[0];
                if(!row.IsUser||row.Step!=0||parentRows.Skip(1).Any(r=>r.IsUser||r.Step==0)
                    ||!DateTimeOffset.TryParse(Json.Text(row.Value,"created_at"),out var created)||created>cutoff)return;
                var record=new JsonObject{
                    ["record_id"]=$"parent:{parentId}:{row.Position}",
                    ["step_index"]=row.Step,
                    ["source"]=Json.Text(row.Value,"source"),
                    ["type"]=Json.Text(row.Value,"type"),
                    ["is_authenticated_user_input"]=true,
                    ["role"]="user",
                    ["native_position"]=1,
                    ["native_segment"]=$"parent:{parentId}",
                    ["created_at"]=row.Value["created_at"]?.DeepClone(),
                    ["truncation"]=new JsonObject{["upstream_fields"]=row.Value["truncated_fields"]?.DeepClone()??new JsonArray(),["bridge_content_truncated"]=false}
                };
                foreach(var key in new[]{"content","tool_calls","truncated_fields","status","error"})
                    if(row.Value[key]!=null)record[key]=row.Value[key]!.DeepClone();
                ReviewAdapter.SeparateNativeEnvelope(record);
                users.Add(record);
                return;
            }
            currentConvRoot=parentConvRoot;
            currentRows=parentRows;
        }
    }

    public static void ValidateTranscriptPath(string path,string conversation,string[] roots,string[]? rootPatterns=null) =>
        ConversationRoots.ValidateTranscriptPath(path,conversation,roots,rootPatterns);
    public static void ValidateComponents(string path)
    {
        for(string? part=Path.GetFullPath(path);part!=null;part=Path.GetDirectoryName(part))if((File.GetAttributes(part)&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("Evidence path contains a reparse point");
    }
}
