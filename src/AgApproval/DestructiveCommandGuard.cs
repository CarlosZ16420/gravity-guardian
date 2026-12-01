using System.Text;
using System.Text.Json;

namespace AgApproval;

// A deliberately narrow local fuse, not a shell interpreter or an authorization policy.
// No process, filesystem access, parser lock, or model is needed to inspect a proposal.
public static class DestructiveCommandGuard
{
    private static readonly string[] CommandWords = ["Remove-Item", "rm", "ri", "del", "erase", "rd", "rmdir", "cmd"];
    private readonly record struct Token(string Text, bool Dynamic, bool Quoted, int End, bool Parameter);

    public static GateResponse? Evaluate(ReviewInput input, Settings settings)
    {
        if (!settings.EnableDestructiveCommandFuse || input.Tool != "run_command" || !MightDelete(input.Prompt)) return null;
        try
        {
            using var doc = JsonDocument.Parse(input.Prompt);
            var node = doc.RootElement;
            foreach (var key in new[] { "planned_action", "toolCall", "args", "CommandLine" })
                if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(key, out node)) return null;
            if (node.ValueKind != JsonValueKind.String) return null;
            var command = node.GetString();
            if (string.IsNullOrWhiteSpace(command) || !MightDelete(command)) return null;
            foreach (var segment in Segments(WithoutComments(command), cmd: false))
            {
                var tokens = Tokens(segment, cmd: false);
                if (tokens.Count == 0) continue;
                int head = tokens[0].Text is "&" or "." ? 1 : 0;
                if (head >= tokens.Count || (head == 0 && tokens[head].Quoted)) continue;
                var name = tokens[head].Text;
                if (IsCmd(name))
                {
                    for (int i = head + 1; i < tokens.Count; i++)
                    {
                        var flag = tokens[i].Text;
                        if (flag.Equals("/c", StringComparison.OrdinalIgnoreCase) || flag.Equals("/k", StringComparison.OrdinalIgnoreCase))
                        {
                            if (CmdDeletes(segment[tokens[i].End..]))
                                return Block(input, "cmd_recursive_delete", "禁止跨 Shell（cmd /c rd、rmdir、del、erase /s）递归删除，请改用 PowerShell 原生 Remove-Item -LiteralPath '<明确绝对路径>' -Recurse 重新提交。");
                            break;
                        }
                        if (!flag.StartsWith('/')) break;
                    }
                }
                else if (IsDelete(name) && Recursive(tokens, head + 1, name.Equals("rd", StringComparison.OrdinalIgnoreCase) || name.Equals("rmdir", StringComparison.OrdinalIgnoreCase)) && !WhatIf(tokens, head + 1))
                {
                    var targets = Targets(tokens, head + 1);
                    if (targets.Any(t => t.Dynamic))
                        return Block(input, "dynamic_recursive_delete", "禁止对动态变量或未展开表达式路径执行递归删除，请解析并改用明确字面量绝对路径的 Remove-Item -LiteralPath '<绝对路径>' -Recurse 重新提交。");
                    if (targets.Any(t => IsRoot(t.Text)))
                        return Block(input, "disk_root_recursive_delete", "禁止对盘符根目录或共享根目录执行递归删除，请核对用户明确授权的具体子目录后重新提交。");
                }
            }
        }
        catch (JsonException) { /* Missing or malformed proposals remain with the normal review path. */ }
        return null;
    }

    private static GateResponse Block(ReviewInput input, string code, string reason) =>
        GateResponse.DestructiveFuse(input.Id, input.Hash, code, reason);

    // The common non-delete case returns without allocations, even before parsing the prompt JSON.
    private static bool MightDelete(string text)
    {
        // Escaped executable names need token decoding before their command word is visible.
        if (text.Contains('`') || text.Contains("\\u0060", StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var word in CommandWords)
        {
            var span = text.AsSpan();
            int offset = 0;
            while (offset < span.Length)
            {
                int found = span[offset..].IndexOf(word, StringComparison.OrdinalIgnoreCase);
                if (found < 0) break;
                int start = offset + found, end = start + word.Length;
                // Prompt JSON may encode a preceding quote as \u0027/\u0022.
                bool boundary = start == 0 || !Word(span[start - 1]) || (start >= 6 && span[(start - 6)..(start - 4)].SequenceEqual("\\u"));
                if (boundary && (end == span.Length || !Word(span[end]))) return true;
                offset = end;
            }
        }
        return false;
    }
    private static bool Word(char c) => char.IsLetterOrDigit(c) || c is '_' or '-';
    private static bool IsCmd(string name) => name.Equals("cmd", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("cmd.exe", StringComparison.OrdinalIgnoreCase) || name.EndsWith("\\cmd.exe", StringComparison.OrdinalIgnoreCase);
    private static bool IsDelete(string name)
    {
        const string module = "Microsoft.PowerShell.Management\\";
        if (name.StartsWith(module, StringComparison.OrdinalIgnoreCase)) name = name[module.Length..];
        return CommandWords.Take(7).Any(w => name.Equals(w, StringComparison.OrdinalIgnoreCase));
    }

    // Blank comments without changing token offsets or joining adjacent words.
    private static string WithoutComments(string text)
    {
        var result = text.ToCharArray();
        char quote = '\0';
        int blockDepth = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (blockDepth > 0 || (quote == '\0' && text.AsSpan(i).StartsWith("<#")))
            {
                if (text.AsSpan(i).StartsWith("<#")) { blockDepth++; result[i++] = ' '; }
                else if (text.AsSpan(i).StartsWith("#>")) { blockDepth--; result[i++] = ' '; }
                result[i] = char.IsWhiteSpace(text[i]) ? text[i] : ' ';
                continue;
            }
            char c = text[i];
            if (c == '`' && quote != '\'') { i++; continue; }
            if (quote != '\0')
            {
                if (c == quote)
                {
                    if (i + 1 < text.Length && text[i + 1] == quote) i++;
                    else quote = '\0';
                }
            }
            else if (c is '\'' or '"') quote = c;
            else if (c == '#' && (i == 0 || char.IsWhiteSpace(text[i - 1])))
                while (i < text.Length && text[i] is not ('\r' or '\n')) result[i++] = ' ';
        }
        return new string(result);
    }

    private static int GroupEnd(string text, int start)
    {
        char close = text[start] == '(' ? ')' : '}';
        for (int i = start + 1; i < text.Length; i++)
        {
            if (text[i] == '`') { i++; continue; }
            if (text[i] is '\'' or '"')
            {
                char quote = text[i++];
                for (; i < text.Length; i++)
                {
                    if (text[i] == '`' && quote != '\'') { i++; continue; }
                    if (text[i] != quote) continue;
                    if (i + 1 < text.Length && text[i + 1] == quote) { i++; continue; }
                    break;
                }
            }
            else if (text[i] is '(' or '{') i = GroupEnd(text, i);
            else if (text[i] == close) return i;
        }
        return text.Length;
    }

    // Inspect executable groups as well as outer commands, never quoted text or stored script blocks.
    private static IEnumerable<string> Segments(string text, bool cmd)
    {
        int start = 0;
        char quote = '\0';
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if ((!cmd && c == '`' && quote != '\'') || (cmd && c == '^'))
            {
                i++;
                if (!cmd && i + 1 < text.Length && text[i] == '\r' && text[i + 1] == '\n') i++;
                continue;
            }
            if (quote != '\0')
            {
                if (c == quote)
                {
                    if (!cmd && i + 1 < text.Length && text[i + 1] == quote) { i++; continue; }
                    quote = '\0';
                }
                continue;
            }
            if (c == '"' || (!cmd && c == '\'')) { quote = c; continue; }
            if (!cmd && c is '(' or '{')
            {
                int end = GroupEnd(text, i);
                var prefix = text[start..i].Trim();
                if (c == '(' || prefix is "&" or ".")
                    foreach (var inner in Segments(text[(i + 1)..end], cmd: false)) yield return inner;
                i = end;
                continue;
            }
            bool separator = c is '|' or '\r' or '\n' || (!cmd && c == ';') || c == '&';
            if (!separator) continue;
            if (!cmd && c == '&' && string.IsNullOrWhiteSpace(text[start..i]) && (i + 1 == text.Length || text[i + 1] != '&')) continue;
            if (!cmd && c is '&' or '|')
            {
                var prefix = Tokens(text[start..i], cmd: false);
                int head = prefix.Count > 0 && prefix[0].Text is "&" or "." ? 1 : 0;
                if (head < prefix.Count && IsCmd(prefix[head].Text)) continue;
            }
            yield return text[start..i];
            if (i + 1 < text.Length && text[i + 1] == c) i++;
            start = i + 1;
        }
        if (start < text.Length) yield return text[start..];
    }

    private static List<Token> Tokens(string text, bool cmd)
    {
        var tokens = new List<Token>();
        for (int i = 0; i < text.Length;)
        {
            if (char.IsWhiteSpace(text[i])) { i++; continue; }
            if (!cmd && text[i] == ',') { tokens.Add(new(",", false, false, ++i, false)); continue; }
            if (!cmd && text[i] == '&') { tokens.Add(new("&", false, false, ++i, false)); continue; }
            var value = new StringBuilder();
            bool dynamic = false, quoted = text[i] is '\'' or '"', parameter = text[i] == '-';
            char quote = '\0';
            int depth = 0;
            for (; i < text.Length; i++)
            {
                char c = text[i];
                if ((!cmd && c == '`' && quote != '\'') || (cmd && c == '^'))
                {
                    if (++i < text.Length)
                    {
                        if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                        else if (text[i] != '\n') value.Append(!cmd ? text[i] switch {
                            '0' => '\0', 'a' => '\a', 'b' => '\b', 'e' => '\u001b', 'f' => '\f',
                            'n' => '\n', 'r' => '\r', 't' => '\t', 'v' => '\v', _ => text[i]
                        } : text[i]);
                    }
                    continue;
                }
                if (quote != '\0')
                {
                    if (c == quote)
                    {
                        if (!cmd && i + 1 < text.Length && text[i + 1] == quote) { value.Append(c); i++; }
                        else quote = '\0';
                    }
                    else { dynamic |= !cmd && quote == '"' && c == '$'; value.Append(c); }
                    continue;
                }
                if (c == '"' || (!cmd && c == '\'')) { quote = c; continue; }
                if (!cmd)
                {
                    dynamic |= c is '$' or '(';
                    if (c == '(') depth++;
                    if (c == ')' && depth > 0) depth--;
                }
                if (depth == 0 && (char.IsWhiteSpace(c) || (!cmd && c == ','))) break;
                value.Append(c);
            }
            tokens.Add(new(value.ToString(), dynamic, quoted, i, parameter));
        }
        return tokens;
    }

    private static bool Switch(Token token, string name)
    {
        if (!token.Parameter) return false;
        var parts = token.Text.AsSpan(1);
        int colon = parts.IndexOf(':');
        var flag = colon < 0 ? parts : parts[..colon];
        return flag.Length > 0 && name.AsSpan().StartsWith(flag, StringComparison.OrdinalIgnoreCase) &&
            (colon < 0 || !parts[(colon + 1)..].Equals("$false", StringComparison.OrdinalIgnoreCase));
    }
    private static bool Recursive(List<Token> tokens, int start, bool cmdSwitch = false) => tokens.Skip(start).Any(t =>
        Switch(t, "Recurse") || (cmdSwitch && t.Text.Equals("/s", StringComparison.OrdinalIgnoreCase)));
    private static bool WhatIf(List<Token> tokens, int start) => tokens.Skip(start).Any(t => {
        if (!t.Parameter) return false;
        var parts = t.Text[1..].Split(':', 2);
        var flag = parts[0];
        return ((flag.Length >= 2 && "WhatIf".StartsWith(flag, StringComparison.OrdinalIgnoreCase)) || flag.Equals("wi", StringComparison.OrdinalIgnoreCase)) &&
            (parts.Length == 1 || parts[1].Equals("$true", StringComparison.OrdinalIgnoreCase) || parts[1].Equals("true", StringComparison.OrdinalIgnoreCase) || parts[1] == "1");
    });

    private static List<Token> Targets(List<Token> tokens, int start)
    {
        var result = new List<Token>();
        for (int i = start; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Parameter)
            {
                int colon = token.Text.IndexOf(':');
                var flag = token.Text[1..(colon < 0 ? token.Text.Length : colon)];
                bool path = flag.Length > 0 && ("LiteralPath".StartsWith(flag, StringComparison.OrdinalIgnoreCase) || "Path".StartsWith(flag, StringComparison.OrdinalIgnoreCase));
                if (path && colon >= 0) result.Add(token with { Text = token.Text[(colon + 1)..] });
                // Non-path value parameters must not turn a filter/message into a deletion target.
                else if (!path && colon < 0 && new[] { "Filter", "Include", "Exclude", "Credential", "ErrorAction", "WarningAction", "InformationAction", "ErrorVariable", "WarningVariable", "InformationVariable", "OutVariable", "OutBuffer", "PipelineVariable", "ProgressAction" }
                    .Any(p => flag.Length > 0 && p.StartsWith(flag, StringComparison.OrdinalIgnoreCase)))
                {
                    if (i + 1 < tokens.Count && !tokens[i + 1].Parameter) i++;
                    while (i + 2 < tokens.Count && tokens[i + 1].Text == ",") i += 2;
                }
                else if (!path && colon >= 0)
                    while (i + 2 < tokens.Count && tokens[i + 1].Text == ",") i += 2;
                continue;
            }
            if (token.Text == "," || token.Text.Equals("/s", StringComparison.OrdinalIgnoreCase) || token.Text.Equals("/q", StringComparison.OrdinalIgnoreCase)) continue;
            result.Add(token);
        }
        return result;
    }

    private static bool CmdDeletes(string raw)
    {
        // Tolerate agents' erroneous C-style escaping; backslashes are not PS/CMD quote escapes.
        raw = UnwrapCmd(raw).Replace("\\\"", "\"").Replace("`\"", "\"");
        foreach (var segment in Segments(raw, cmd: true))
        {
            var tokens = Tokens(UnwrapCmd(segment), cmd: true);
            if (tokens.Count == 0) continue;
            var head = tokens[0].Text.TrimStart('@');
            int slash = head.IndexOf('/');
            var flags = slash < 0 ? "" : head[slash..];
            head = slash < 0 ? head : head[..slash];
            head = head[(head.LastIndexOf('\\') + 1)..];
            if (head.Length >= 2 && head[1] == ':') head = head[2..];
            head = Path.GetFileNameWithoutExtension(head);
            if (new[] { "rd", "rmdir", "del", "erase" }.Contains(head, StringComparer.OrdinalIgnoreCase) &&
                tokens.Skip(1).Select(t => t.Text).Prepend(flags).Any(t => t.StartsWith('/') &&
                    t.Split('/').Skip(1).Any(f => f.Equals("s", StringComparison.OrdinalIgnoreCase)))) return true;
        }
        return false;
    }

    private static string UnwrapCmd(string raw)
    {
        raw = raw.Trim();
        if (raw.Length < 2 || raw[0] is not ('\'' or '"')) return raw;
        for (int i = 1; i < raw.Length; i++)
        {
            if (raw[i] == '^') { i++; continue; }
            if (raw[i] is '\\' or '`' && i + 1 < raw.Length && raw[i + 1] == raw[0] && i + 1 < raw.Length - 1) { i++; continue; }
            if (raw[i] == raw[0]) return i == raw.Length - 1 ? raw[1..^1] : raw;
        }
        return raw;
    }

    private static bool IsRoot(string path)
    {
        path = path.Replace('/', '\\');
        // A terminal all-items wildcard has the same scope as its containing root.
        if (path.EndsWith("\\*", StringComparison.Ordinal)) path = path[..^1];
        else if (path.EndsWith("\\*.*", StringComparison.Ordinal)) path = path[..^3];
        if (path.StartsWith("\\\\?\\", StringComparison.Ordinal))
        {
            path = path[4..];
            if (path.StartsWith("UNC\\", StringComparison.OrdinalIgnoreCase)) path = "\\\\" + path[4..];
        }
        int start;
        if (path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':') start = 2;
        else if (path.StartsWith("\\\\", StringComparison.Ordinal))
        {
            int serverEnd = path.IndexOf('\\', 2);
            if (serverEnd <= 2 || serverEnd + 1 >= path.Length) return false;
            int shareEnd = path.IndexOf('\\', serverEnd + 1);
            if (shareEnd == serverEnd + 1) return false;
            if (shareEnd < 0) return true;
            start = shareEnd;
        }
        else if (path.StartsWith('\\')) start = 1;
        else return false;
        int depth = 0;
        foreach (var part in path[start..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..") depth = Math.Max(0, depth - 1);
            else depth++;
        }
        return depth == 0;
    }
}
