using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Encodings.Web;
using System.Text.Unicode;

namespace AgApproval;

public sealed record ReviewerSelection(string Model, string Effort);
public sealed record CustomModelEntry(string Id, string? DisplayName = null);

public sealed class Settings
{
    public static readonly ReviewerSelection DefaultReviewerSelection = new("codex-auto-review", "low");
    private ReviewerSelection reviewerSelection = DefaultReviewerSelection;
    public string Model { get => Selection.Model; set => reviewerSelection = Selection with { Model = value }; }
    public string Effort { get => Selection.Effort; set => reviewerSelection = Selection with { Effort = value }; }
    public int? ReviewerSettingsVersion { get; set; }
    public List<CustomModelEntry> CustomModels { get; set; } = [];
    public static readonly IReadOnlyList<CustomModelEntry> PresetModels = Array.AsReadOnly(new[] {
        new CustomModelEntry("gpt-6-luna", "ChatGPT 6.0 Luna"), new CustomModelEntry("codex-auto-review", "Codex Reviewer") });
    public static readonly IReadOnlyList<string> Efforts = Array.AsReadOnly(new[] { "low", "medium", "high", "xhigh", "max" });
    [System.Text.Json.Serialization.JsonIgnore]
    public ReviewerSelection Selection => Volatile.Read(ref reviewerSelection);

    public void SetReviewerSelection(ReviewerSelection selection) => Volatile.Write(ref reviewerSelection, NormalizeSelection(selection));
    public static bool IsValidModelId(string? id) => id is { Length: > 0 and <= 128 } &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':' or '/');
    public static ReviewerSelection NormalizeSelection(ReviewerSelection selection)
    {
        if (!IsValidModelId(selection.Model)) throw new InvalidDataException("Invalid model ID (use 1–128 letters, digits, - _ . : /)");
        var effort = selection.Effort?.ToLowerInvariant();
        if (effort == null || !Efforts.Contains(effort)) throw new InvalidDataException("Invalid reasoning effort");
        return new(selection.Model, effort);
    }
    internal void ValidateReviewerSettings()
    {
        SetReviewerSelection(Selection);
        if (CustomModels == null || CustomModels.Count > 256) throw new InvalidDataException("Invalid custom models");
        var ids = new HashSet<string>(PresetModels.Select(m => m.Id), StringComparer.Ordinal);
        foreach (var model in CustomModels)
            if (model == null || !IsValidModelId(model.Id) || !ids.Add(model.Id) ||
                model.DisplayName is { Length: > 128 } || model.DisplayName?.Any(char.IsControl) == true)
                throw new InvalidDataException("Invalid or duplicate custom model");
    }
    public string? Proxy { get; set; }
    public string DataDirectory { get; set; } = "";
    public string PolicyDirectory { get; set; } = "";
    public string CodexHome { get; set; } = "";
    public string AntigravityConfigDirectory { get; set; } = "";
    public string[] TranscriptRoots { get; set; } = [];
    public string[] TranscriptRootPatterns { get; set; } = [];
    public int ReviewTimeoutSeconds { get; set; } = 90;
    public int HookTimeoutSeconds { get; set; } = 100;
    public int MaxInputBytes { get; set; } = 1048576;
    public int MaxQueue { get; set; } = 8;
    public bool EnableNativeRouting { get; set; } = true;
    private volatile bool bypassMcpReview;
    public bool BypassMcpReview { get => bypassMcpReview; set => bypassMcpReview = value; }
    private string[] mcpAllowlist = [];
    public string[] McpAllowlist { get => Volatile.Read(ref mcpAllowlist); set => Volatile.Write(ref mcpAllowlist, value ?? []); }
    private volatile bool delegateWorkspaceWrites;
    public bool DelegateWorkspaceWrites { get => delegateWorkspaceWrites; set => delegateWorkspaceWrites = value; }
    private volatile bool delegateSandboxedCommands;
    public bool DelegateSandboxedCommands { get => delegateSandboxedCommands; set => delegateSandboxedCommands = value; }
    private volatile bool delegateWebSearch;
    public bool DelegateWebSearch { get => delegateWebSearch; set => delegateWebSearch = value; }
    public static bool IsValidMcpPattern(string? pattern) =>
        pattern is { Length: > 0 and <= 128 } &&
        pattern.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':' or '/' or '*' or '?') &&
        !pattern.StartsWith('/') && !pattern.EndsWith('/') && pattern.Count(c=>c=='/')<=1 &&
        (pattern.StartsWith("mcp_",StringComparison.OrdinalIgnoreCase) ? pattern[4..] : pattern)
            .Any(c => c is not ('*' or '?' or '/'));
    internal void ValidateMcpSettings()
    {
        var entries = McpAllowlist ?? [];
        if (entries.Length > 256) throw new InvalidDataException("Invalid MCP allowlist (at most 256 patterns)");
        var normalized = new string[entries.Length];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < entries.Length; i++)
        {
            var raw = entries[i]?.Trim();
            if (!IsValidMcpPattern(raw))
                throw new InvalidDataException("Invalid MCP allowlist pattern (use 1–128 ASCII letters, digits, - _ . : / * ? with a non-wildcard scope; use bypassMcpReview to skip review for all MCP tools)");
            if (!seen.Add(raw!))
                throw new InvalidDataException("Duplicate MCP allowlist pattern: " + raw);
            normalized[i] = raw!;
        }
        McpAllowlist = normalized;
    }
    public string GuardianPath { get; set; } = "";
    public string[] GuardianPrefixArguments { get; set; } = [];
    public bool EnableNativeState { get; set; }
    public bool EnableNativeAskHandoff { get; set; }
    public bool EscalateAuthorizedDenials { get; set; } = true;
    private volatile bool delegateProtectedPaths = true;
    public bool DelegateProtectedPaths { get => delegateProtectedPaths; set => delegateProtectedPaths = value; }
    private volatile bool enableDestructiveCommandFuse = true;
    public bool EnableDestructiveCommandFuse { get => enableDestructiveCommandFuse; set => enableDestructiveCommandFuse = value; }
    private volatile bool unattendedMode;
    public bool UnattendedMode { get => unattendedMode; set => unattendedMode = value; }
    private volatile bool takeoverAntigravity = true;
    public bool TakeoverAntigravity { get => takeoverAntigravity; set => takeoverAntigravity = value; }
    private volatile bool takeoverOrca = true;
    public bool TakeoverOrca { get => takeoverOrca; set => takeoverOrca = value; }
    internal object PublicationLock { get; } = new();
    internal List<Task> PendingReviewPublications { get; } = [];
    public string NativeStateLogPath { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),"Antigravity","logs","main.log");
    public int NativeStateTimeoutMilliseconds { get; set; } = 4000;
    public int MaxNativeHistoryBytes { get; set; } = 8388608;
    private volatile bool enableDetailedLogs;
    public bool EnableDetailedLogs { get => enableDetailedLogs; set => enableDetailedLogs = value; }
    public int MaxLogSegmentBytes { get; set; } = 16 * 1024 * 1024;
    public string PipeName { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore]
    public string? PortableRoot { get; internal set; }
    public bool DetailedLogsActive => enableDetailedLogs || string.Equals(Environment.GetEnvironmentVariable("AG_APPROVAL_DETAILED_LOGS"), "1", StringComparison.Ordinal);

    internal static Settings Read(string path)
    {
        var text = File.ReadAllText(path);
        var settings = JsonSerializer.Deserialize<Settings>(text, Json.Options)
            ?? throw new InvalidDataException("Empty configuration");
        var layout = StorageLayout.FromConfig(path);
        if (layout != null) layout.Resolve(settings);
        else if (JsonNode.Parse(text)?["schemaVersion"]?.GetValue<int>() == 2)
            throw new InvalidDataException("Portable configuration requires portable.json");
        return settings;
    }

    public static Settings Load(string path)
    {
        var s = Read(path);
        s.Validate(path);
        return s;
    }

    internal void Validate(string path)
    {
        if (PortableRoot != null && !new StorageLayout(PortableRoot).IsConnected(AntigravityConfigDirectory))
            throw new InvalidDataException("Portable application is not connected to Antigravity");
        ValidateReviewerSettings();
        ValidateMcpSettings();
        foreach (var p in new[] { DataDirectory, PolicyDirectory, CodexHome, AntigravityConfigDirectory })
            if (!Path.IsPathFullyQualified(p)) throw new InvalidDataException("Configuration paths must be absolute");
        if(string.IsNullOrWhiteSpace(GuardianPath))
            GuardianPath=Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!,"native","ag-guardian-host.exe");
        if(!Path.IsPathFullyQualified(GuardianPath)||!File.Exists(GuardianPath))
            throw new InvalidDataException("Native Guardian executable is missing");
        if(GuardianPrefixArguments.Length>0)throw new InvalidDataException("Native Guardian prefix arguments are reserved for in-process test fixtures");
        if(EnableNativeState&&!Path.IsPathFullyQualified(NativeStateLogPath))throw new InvalidDataException("Native state log path must be absolute");
        if(NativeStateTimeoutMilliseconds is < 100 or > 5000 || MaxNativeHistoryBytes is < 262144 or > 8388608)throw new InvalidDataException("Invalid native state/history limits");
        if (ReviewTimeoutSeconds is < 1 or > 120 || HookTimeoutSeconds <= ReviewTimeoutSeconds || HookTimeoutSeconds > 150)
            throw new InvalidDataException("Invalid nested deadlines");
        if (MaxInputBytes is < 1024 or > 1048576 || MaxQueue is < 1 or > 32)
            throw new InvalidDataException("Invalid resource limits");
        if(MaxLogSegmentBytes is < 65536 or > 67108864)
            throw new InvalidDataException("Invalid log segment size limit");
        TranscriptRoots ??= [];
        TranscriptRootPatterns ??= [];
        if (TranscriptRoots.Any(p => string.IsNullOrWhiteSpace(p) || !Path.IsPathFullyQualified(p)))
            throw new InvalidDataException("Transcript roots must be explicit absolute paths");
        ConversationRoots.ValidatePatterns(TranscriptRootPatterns);
        if (TranscriptRoots.Length == 0 && TranscriptRootPatterns.Length == 0)
            throw new InvalidDataException("At least one transcript root or transcript root pattern is required");
        if (string.IsNullOrEmpty(PipeName))
        {
            var owner = OperatingSystem.IsWindows() ? WindowsIdentity.GetCurrent().User!.Value : Environment.UserName;
            PipeName = "gravity-guardian-" + Json.Hash(owner + Path.GetFullPath(path))[..20];
        }
    }

    // Keep the switch in the data directory so plugin updates preserve the user's choice.
    private string TakeoverPausePath => Path.IsPathFullyQualified(DataDirectory)
        ? Path.Combine(DataDirectory, "approval-takeover-paused")
        : throw new InvalidDataException("Data directory must be an absolute path");

    internal bool IsTakeoverEnabled() => !File.Exists(TakeoverPausePath);

    internal bool IsHostTakeoverEnabled(HostKind host) => host switch
    {
        HostKind.Antigravity => TakeoverAntigravity,
        HostKind.Orca => TakeoverOrca,
        _ => TakeoverAntigravity || TakeoverOrca
    };

    internal void SetTakeoverEnabled(bool enabled)
    {
        var path = TakeoverPausePath;
        if (enabled)
        {
            if (Directory.Exists(DataDirectory)) File.Delete(path);
            return;
        }

        Directory.CreateDirectory(DataDirectory);
        using var pause = File.Open(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
    }
}

public static class Json
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = false };
    // This JSON is sent as model text, not embedded into HTML. Preserve Unicode to avoid
    // turning every Chinese character into six ASCII characters and inflating model input.
    public static readonly JsonSerializerOptions PromptOptions = new(JsonSerializerDefaults.Web) {
        WriteIndented = false, Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
    };
    // Local pipe frames are never embedded in HTML. Keep this separate from display JSON.
    public static readonly JsonSerializerOptions IpcOptions = new(JsonSerializerDefaults.Web) {
        WriteIndented = false, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    public static string Encode(object value) => JsonSerializer.Serialize(value, Options);
    public static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    public static string? Text(JsonNode? node, string key) => node?[key]?.GetValue<string>();
    public static async Task<string> ReadBoundedAsync(TextReader reader, int maxBytes, CancellationToken ct)
    {
        var text = new StringBuilder(); var buffer = new char[4096]; int count;
        long totalBytes = 0; bool exceeded = false;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), ct)) > 0)
        {
            totalBytes += Encoding.UTF8.GetByteCount(buffer, 0, count);
            if (!exceeded)
            {
                if (totalBytes > maxBytes) exceeded = true;
                else text.Append(buffer, 0, count);
            }
            if (totalBytes > 32L * 1024 * 1024) break;
        }
        if (exceeded) throw new InvalidDataException("Input too large");
        return text.ToString();
    }
}

public sealed record GateResponse(string Decision, string Reason, string Status, string RequestId, string ActionHash)
{
    public string ReasonCode { get; init; } = "unknown";
    public string? Risk { get; init; }
    public string? UserAuthorization { get; init; }
    public string? Rationale { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? OriginalDecision { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? OriginalReasonCode { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public GateResponse? NativeApprovalHandoff { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? DecisionSource { get; init; }
    public static GateResponse UnattendedDenial(GateResponse original)
    {
        if (original.Decision is not ("force_ask" or "ask")) return original;
        const string directive = "Unattended mode is enabled: the user is currently unavailable to provide manual approval, so this action was automatically denied and not executed. Do not retry this action, do not attempt to achieve the same effect via workarounds or indirect execution, and do not wait for immediate approval. Skip this blocked operation for now and continue with any other independent parts of the task that do not depend on it. If no other useful progress can be made because all remaining work depends on this blocked step, pause work, report what has been completed, and clearly state the exact operation awaiting human approval when the user returns.";
        bool authorizedDenial = original.ReasonCode == "policy_denied_user_authorized";
        var risk = string.IsNullOrWhiteSpace(original.Risk) ? "high" : original.Risk;
        var auth = string.IsNullOrWhiteSpace(original.UserAuthorization) ? "unknown" : original.UserAuthorization;
        var rationale = string.IsNullOrWhiteSpace(original.Rationale) ? "Policy denied this action." : original.Rationale;
        var context = authorizedDenial
            ? $" Original review context: automatic review denied this action (risk: {risk}, authorization: {auth}) and would normally require human confirmation. Rationale: {rationale}"
            : original.ReasonCode == "native_plan_approval"
                ? " Original review context: exiting plan mode requires native human approval of the plan."
                : original.ReasonCode == "native_ask_rule"
                    ? $" Original review context: native permission Ask rules require human approval. {original.Reason}"
                    : $" Original review context (reasonCode: {original.ReasonCode}): {original.Reason}";
        return original with { Decision = "deny", Status = authorizedDenial || original.ReasonCode is "native_ask_rule" or "native_plan_approval" ? "denied" : original.Status,
            ReasonCode = "unattended_human_handoff_denied", Reason = directive + context,
            OriginalDecision = original.Decision, OriginalReasonCode = original.ReasonCode };
    }
    public object HookOutput => new { decision = Decision, reason = Reason };
    public static GateResponse Delegate(string id,string hash,ReviewRoute route) =>
        new("allow", $"Native permission rules decide this operation ({ReviewRoute.Version}/{route.RuleId}). No additional permissions were granted by this hook.", "delegated",id,hash){ReasonCode="native_delegation"};
    public static GateResponse NeedsHuman(string id, string hash, string reason,string code="reviewer_unavailable") =>
        new("force_ask", "Codex automatic review could not reach a valid decision. Human approval is required before execution. This is not a model denial. " + reason, "review_failed", id, hash){ReasonCode=code};
    public static GateResponse AuthorizedDenial(string id, string hash, string risk, string rationale, string userAuthorization = "high") =>
        new("force_ask", $"Codex 自动审核拒绝了此操作（风险 {risk}），但判定{(userAuthorization == "high" ? "你已明确授权（high）" : "此操作具有中等用户授权依据（medium）")}。只有你在此确认后才会执行。理由：{rationale}",
            "escalated", id, hash){ReasonCode="policy_denied_user_authorized",Risk=risk,UserAuthorization=userAuthorization,Rationale=rationale};
    public static GateResponse NativeAsk(string id,string hash,string reason,string code) =>
        new("ask","Codex review encountered a technical failure. Antigravity applies its existing permissions and asks when required. "+reason,"review_failed",id,hash){ReasonCode=code};
    public static GateResponse Failure(string id, string hash, string reason,string code="request_invalid") =>
        new("deny", "Automatic approval review could not be completed. The action was not executed. This is a review failure, not a determination that the action is unsafe. Do not bypass the approval check. Repair the evidence or review pipeline; do not ask for the same authorization repeatedly. " + reason, "review_failed", id, hash){ReasonCode=code};
    public static GateResponse OversizedForAgentRetry(string id, string hash, string detail) =>
        new("deny", "Automatic approval request exceeds the single-call context budget (" + detail + "). This is a payload size limit, not a policy denial or human approval prompt. Do not stop the task or ask the human for approval on this size limit: split this tool call into smaller incremental requests (for example, smaller targeted edit_file blocks, write_file with an initial section followed by Append=true chunks, or shorter commands) and resend.", "review_failed", id, hash){ReasonCode="request_too_large_retry_smaller"};
    public static GateResponse HostProtectedRedirect(string id, string hash, string detail) =>
        new("deny", detail, "redirected", id, hash){ReasonCode="host_protected_redirect"};
    public static GateResponse DestructiveFuse(string id, string hash, string reasonCode, string reason) =>
        new("deny", reason, "blocked", id, hash) { ReasonCode = reasonCode };
    public static GateResponse Repeated(string id,string hash,string reason)=>new("deny",reason,"blocked",id,hash){ReasonCode="duplicate_policy_denial"};
}
