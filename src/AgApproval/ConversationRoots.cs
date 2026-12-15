using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgApproval;

public enum HostKind
{
    Unknown = 0,
    Antigravity = 1,
    Orca = 2
}

public sealed record ParsedRootPattern(string Raw, string Prefix, string[] SuffixSegments);

public static class ConversationRoots
{
    public static readonly Regex WildcardSegmentRegex = new("^[A-Za-z0-9_-]{1,128}$", RegexOptions.CultureInvariant);

    public static string[] DefaultPatterns()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return string.IsNullOrWhiteSpace(appData)
            ? []
            : [Path.Combine(appData, "orca", "agy-sessions", "*", "brain")];
    }

    public static bool TryParsePattern(string? pattern, out ParsedRootPattern? parsed, out string? error)
    {
        parsed = null;
        error = null;

        if (string.IsNullOrWhiteSpace(pattern))
        {
            error = "Pattern must not be empty.";
            return false;
        }
        if (pattern != pattern.Trim() || pattern.Any(char.IsControl))
        {
            error = "Pattern must not have leading/trailing whitespace or control characters.";
            return false;
        }
        if (pattern.StartsWith(@"\\", StringComparison.Ordinal) || pattern.StartsWith("//", StringComparison.Ordinal))
        {
            error = "UNC or network paths are not supported.";
            return false;
        }
        if (!Path.IsPathFullyQualified(pattern))
        {
            error = "Pattern must be an absolute path.";
            return false;
        }
        if (pattern.Contains('%') || pattern.Contains('$'))
        {
            error = "Environment variables in pattern must already be expanded.";
            return false;
        }
        if (pattern.Contains('?') || pattern.Contains('[') || pattern.Contains(']'))
        {
            error = "Pattern supports only a single '*' wildcard segment.";
            return false;
        }
        if (pattern.Count(c => c == '*') != 1)
        {
            error = "Pattern must contain exactly one '*' wildcard.";
            return false;
        }

        var root = Path.GetPathRoot(pattern);
        if (string.IsNullOrEmpty(root))
        {
            error = "Pattern must have a valid path root.";
            return false;
        }
        if (OperatingSystem.IsWindows() &&
            (root.Length != 3 || !char.IsAsciiLetter(root[0]) || root[1] != ':' || (root[2] != '\\' && root[2] != '/')))
        {
            error = "Pattern must use a standard Windows drive root.";
            return false;
        }

        var rest = pattern[root.Length..];
        if (rest.Contains(':'))
        {
            error = "Pattern must not contain colons after the drive root.";
            return false;
        }

        var trimmedRest = rest.TrimEnd('\\', '/');
        if (trimmedRest.Length == 0)
        {
            error = "Pattern cannot point to a drive root.";
            return false;
        }

        var segments = trimmedRest.Split(['\\', '/'], StringSplitOptions.None);
        var invalidFileChars = Path.GetInvalidFileNameChars();
        foreach (var seg in segments)
        {
            if (seg.Length == 0 || seg is "." or "..")
            {
                error = "Pattern must not contain empty, '.', or '..' path segments.";
                return false;
            }
            if (seg != "*" && seg.IndexOfAny(invalidFileChars) >= 0)
            {
                error = $"Pattern segment '{seg}' contains invalid path characters.";
                return false;
            }
        }

        int starIndex = Array.IndexOf(segments, "*");
        if (starIndex < 0)
        {
            error = "The '*' wildcard must occupy a complete path segment.";
            return false;
        }
        if (starIndex < 2)
        {
            error = "Pattern must have at least two fixed directory segments before '*'.";
            return false;
        }

        string prefix;
        try
        {
            prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine([root, .. segments[..starIndex]])));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = "Pattern prefix could not be normalized.";
            return false;
        }

        var suffix = segments[(starIndex + 1)..];
        parsed = new ParsedRootPattern(pattern, prefix, suffix);
        return true;
    }

    public static void ValidatePatterns(string[]? patterns)
    {
        foreach (var pattern in patterns ?? [])
        {
            if (!TryParsePattern(pattern, out _, out var error))
                throw new InvalidDataException($"Invalid transcript root pattern '{pattern}': {error}");
        }
    }

    public static string? ResolveConversationRoot(
        string? targetPath,
        string? conversationId,
        string[]? staticRoots,
        string[]? rootPatterns)
    {
        if (!Guid.TryParse(conversationId, out _) || string.IsNullOrWhiteSpace(targetPath) || !Path.IsPathFullyQualified(targetPath))
            return null;
        if (targetPath.StartsWith(@"\\", StringComparison.Ordinal) || targetPath.StartsWith("//", StringComparison.Ordinal) ||
            targetPath.Contains('*') || targetPath.Contains('?'))
            return null;

        var rawRoot = Path.GetPathRoot(targetPath);
        if (string.IsNullOrEmpty(rawRoot))
            return null;
        var rawRest = targetPath[rawRoot.Length..];
        if (rawRest.Contains(':'))
            return null;
        foreach (var seg in rawRest.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg is "." or "..")
                return null;
        }

        string full;
        try
        {
            full = Path.GetFullPath(targetPath);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        if (full.StartsWith(@"\\", StringComparison.Ordinal) || full.StartsWith("//", StringComparison.Ordinal))
            return null;
        var normalizedRoot = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(normalizedRoot) || full[normalizedRoot.Length..].Contains(':'))
            return null;

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        foreach (var root in staticRoots ?? [])
        {
            if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
                continue;
            string candidate;
            try
            {
                candidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(root, conversationId)));
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            if (full.StartsWith(candidate + Path.DirectorySeparatorChar, comparison))
                return candidate;
        }

        foreach (var pattern in rootPatterns ?? [])
        {
            if (!TryParsePattern(pattern, out var parsed, out _) || parsed == null)
                continue;
            if (!full.StartsWith(parsed.Prefix + Path.DirectorySeparatorChar, comparison))
                continue;

            var remainder = full[(parsed.Prefix.Length + 1)..];
            var parts = remainder.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            int convIdx = 1 + parsed.SuffixSegments.Length;
            if (parts.Length <= convIdx + 1)
                continue;
            if (!WildcardSegmentRegex.IsMatch(parts[0]))
                continue;

            bool suffixMatched = true;
            for (int i = 0; i < parsed.SuffixSegments.Length; i++)
            {
                if (!string.Equals(parts[1 + i], parsed.SuffixSegments[i], comparison))
                {
                    suffixMatched = false;
                    break;
                }
            }
            if (!suffixMatched)
                continue;

            if (!string.Equals(parts[convIdx], conversationId, comparison))
                continue;

            return Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(Path.Combine([parsed.Prefix, parts[0], .. parts[1..(convIdx + 1)]])));
        }

        return null;
    }

    public static string ValidateTranscriptPath(
        string path,
        string conversation,
        string[]? staticRoots,
        string[]? rootPatterns = null)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new InvalidDataException("Transcript path must be absolute");

        var full = Path.GetFullPath(path);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var convRoot = ResolveConversationRoot(path, conversation, staticRoots, rootPatterns);
        if (convRoot == null)
            throw new InvalidDataException("Transcript path is not owned by this conversation");

        var expectedPrimary = Path.GetFullPath(Path.Combine(convRoot, ".system_generated", "logs", "transcript.jsonl"));
        var expectedFull = Path.GetFullPath(Path.Combine(convRoot, ".system_generated", "logs", "transcript_full.jsonl"));
        if (!string.Equals(full, expectedPrimary, comparison) && !string.Equals(full, expectedFull, comparison))
            throw new InvalidDataException("Transcript path is not owned by this conversation");

        ReviewContext.ValidateComponents(full);
        return convRoot;
    }

    private static bool IsOrcaPath(string fullPath)
    {
        var sep = Path.DirectorySeparatorChar;
        var normalized = sep == '/' ? fullPath : fullPath.Replace('/', sep);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return normalized.Contains($"{sep}orca{sep}agy-sessions{sep}", comparison);
    }

    private static bool TryNormalizeAbsoluteCandidate(string? candidatePath, out string full)
    {
        full = "";
        if (string.IsNullOrWhiteSpace(candidatePath) || !Path.IsPathFullyQualified(candidatePath))
            return false;
        if (candidatePath.StartsWith(@"\\", StringComparison.Ordinal) || candidatePath.StartsWith("//", StringComparison.Ordinal) ||
            candidatePath.Contains('*') || candidatePath.Contains('?'))
            return false;
        var rawRoot = Path.GetPathRoot(candidatePath);
        if (string.IsNullOrEmpty(rawRoot))
            return false;
        var rawRest = candidatePath[rawRoot.Length..];
        if (rawRest.Contains(':'))
            return false;
        foreach (var seg in rawRest.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg is "." or "..")
                return false;
        }
        try
        {
            full = Path.GetFullPath(candidatePath);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
        if (full.StartsWith(@"\\", StringComparison.Ordinal) || full.StartsWith("//", StringComparison.Ordinal))
            return false;
        var normalizedRoot = Path.GetPathRoot(full);
        return !string.IsNullOrEmpty(normalizedRoot) && !full[normalizedRoot.Length..].Contains(':');
    }

    private static HostKind IdentifyFromPathPrefix(string? candidatePath, Settings settings)
    {
        if (!TryNormalizeAbsoluteCandidate(candidatePath, out var full))
            return HostKind.Unknown;

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        foreach (var pattern in settings.TranscriptRootPatterns ?? [])
        {
            if (!TryParsePattern(pattern, out var parsed, out _) || parsed == null)
                continue;
            if (!full.StartsWith(parsed.Prefix + Path.DirectorySeparatorChar, comparison))
                continue;

            var remainder = full[(parsed.Prefix.Length + 1)..];
            var parts = remainder.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 1 + parsed.SuffixSegments.Length)
                continue;
            if (!WildcardSegmentRegex.IsMatch(parts[0]))
                continue;

            bool suffixMatched = true;
            for (int i = 0; i < parsed.SuffixSegments.Length; i++)
            {
                if (!string.Equals(parts[1 + i], parsed.SuffixSegments[i], comparison))
                {
                    suffixMatched = false;
                    break;
                }
            }
            if (suffixMatched)
                return HostKind.Orca;
        }

        foreach (var root in settings.TranscriptRoots ?? [])
        {
            if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
                continue;
            string candidate;
            try
            {
                candidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }
            if (full.StartsWith(candidate + Path.DirectorySeparatorChar, comparison) ||
                string.Equals(full, candidate, comparison))
            {
                return IsOrcaPath(full) ? HostKind.Orca : HostKind.Antigravity;
            }
        }

        return HostKind.Unknown;
    }

    public static HostKind IdentifyHost(JsonNode? payload, Settings settings)
    {
        var conversationId = Json.Text(payload, "conversationId");
        var transcriptPath = Json.Text(payload, "transcriptPath");
        var artifactDir = Json.Text(payload, "artifactDirectoryPath");

        if (ResolveConversationRoot(transcriptPath, conversationId, null, settings.TranscriptRootPatterns) != null)
            return HostKind.Orca;
        if (ResolveConversationRoot(transcriptPath, conversationId, settings.TranscriptRoots, null) != null)
            return IsOrcaPath(Path.GetFullPath(transcriptPath!)) ? HostKind.Orca : HostKind.Antigravity;

        var byTranscript = IdentifyFromPathPrefix(transcriptPath, settings);
        if (byTranscript != HostKind.Unknown)
            return byTranscript;

        var byArtifact = IdentifyFromPathPrefix(artifactDir, settings);
        if (byArtifact != HostKind.Unknown)
            return byArtifact;

        foreach (var envName in new[] { "ORCA_CLI_COMMAND", "ORCA_TERMINAL_HANDLE", "ORCA_SESSION_ID" })
        {
            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(envName)))
                return HostKind.Orca;
        }

        return HostKind.Unknown;
    }
}
