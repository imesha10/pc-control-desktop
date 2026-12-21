using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PcControlDesktop.Models;

namespace PcControlDesktop.Services;

/// <summary>
/// Parses and applies PC Control Desktop's declarative script options specification (<c>@pccontrol</c>).
/// Works across Bash (.sh), PowerShell (.ps1), Batch (.bat/.cmd), Python (.py), and Node (.js/.mjs) scripts.
/// </summary>
public static partial class ScriptOptionParser
{
    private const int MaxValueLength = 256;

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,63}$")]
    private static partial Regex ValidOptionNameRegex();

    [GeneratedRegex(@"^[\t ]*(?:#|::|//|[Rr][Ee][Mm](?:[\t ]+|$))[\t ]*(.*)$")]
    private static partial Regex CommentLineRegex();

    [GeneratedRegex(@"^@pccontrol:(option|choice|option-json|options-json)(?:[\t ]+(.*))?$", RegexOptions.IgnoreCase)]
    private static partial Regex DirectiveRegex();

    [GeneratedRegex(@"""([^""]+\.(?:sh|bash|zsh|ps1|bat|cmd|py|js|mjs|cjs))""|'([^']+\.(?:sh|bash|zsh|ps1|bat|cmd|py|js|mjs|cjs))'|([^\s""'=]+\.(?:sh|bash|zsh|ps1|bat|cmd|py|js|mjs|cjs))", RegexOptions.IgnoreCase)]
    private static partial Regex ScriptFileTokenRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_.\-/:={}\s]+$")]
    private static partial Regex SafeArgTemplateRegex();

    public static bool IsValidOptionName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && ValidOptionNameRegex().IsMatch(name.Trim());

    public static string SanitizeOptionValue(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        string cleaned = value
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal)
            .Replace("\0", string.Empty, StringComparison.Ordinal)
            .Trim();
        return cleaned.Length > MaxValueLength ? cleaned[..MaxValueLength] : cleaned;
    }

    /// <summary>
    /// Parses all <c>@pccontrol:option</c>, <c>@pccontrol:choice</c>, <c>@pccontrol:option-json</c>,
    /// and <c>@pccontrol:options-json</c> directives from a script header snippet.
    /// </summary>
    public static List<ScriptOptionDefinition> Parse(string? scriptContent)
    {
        var results = new List<ScriptOptionDefinition>();
        if (string.IsNullOrWhiteSpace(scriptContent))
            return results;

        var byName = new Dictionary<string, ScriptOptionDefinition>(StringComparer.OrdinalIgnoreCase);
        var explicitKind = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ScriptOptionDefinition? lastOption = null;

        string[] lines = scriptContent
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("\r", "\n", StringComparison.Ordinal)
            .Split('\n');

        foreach (string rawLine in lines)
        {
            var cm = CommentLineRegex().Match(rawLine);
            if (!cm.Success) continue;

            string body = cm.Groups[1].Value.Trim();
            if (!body.StartsWith("@pccontrol:", StringComparison.OrdinalIgnoreCase))
                continue;

            var dm = DirectiveRegex().Match(body);
            if (!dm.Success) continue;

            string verb = dm.Groups[1].Value.ToLowerInvariant();
            string payload = dm.Groups[2].Value.Trim();

            switch (verb)
            {
                case "option":
                {
                    var attrs = ParseKeyValueAttributes(payload);
                    if (!attrs.TryGetValue("name", out string? rawName) || !IsValidOptionName(rawName))
                        continue;

                    string name = rawName.Trim();
                    bool hasExplicitType = attrs.TryGetValue("type", out string? typeStr) && !string.IsNullOrWhiteSpace(typeStr);
                    ScriptOptionKind kind = ParseKind(typeStr);

                    string label = attrs.TryGetValue("label", out string? lbl) && !string.IsNullOrWhiteSpace(lbl)
                        ? lbl.Trim()
                        : HumanizeOptionName(name);
                    string defVal = attrs.TryGetValue("default", out string? def) ? SanitizeOptionValue(def) : string.Empty;
                    string desc = attrs.TryGetValue("desc", out string? d1) ? d1.Trim()
                        : (attrs.TryGetValue("description", out string? d2) ? d2.Trim() : string.Empty);
                    bool allowCustom = (attrs.TryGetValue("custom", out string? c1) && ScriptOptionDefinition.IsTruthy(c1))
                        || (attrs.TryGetValue("allowCustom", out string? c2) && ScriptOptionDefinition.IsTruthy(c2));
                    string argTpl = attrs.TryGetValue("arg", out string? a1) ? a1.Trim()
                        : (attrs.TryGetValue("flag", out string? a2) ? a2.Trim() : string.Empty);
                    if (!string.IsNullOrWhiteSpace(argTpl) && !IsSafeArgTemplate(argTpl))
                        argTpl = string.Empty;

                    List<ScriptOptionChoice> choices = [];
                    if (attrs.TryGetValue("choices", out string? inlineChoices) && !string.IsNullOrWhiteSpace(inlineChoices))
                    {
                        choices.AddRange(ParseInlineChoices(inlineChoices));
                    }

                    if (!hasExplicitType)
                    {
                        kind = choices.Count > 0 ? ScriptOptionKind.Choice : ScriptOptionKind.Choice;
                    }
                    else
                    {
                        explicitKind.Add(name);
                    }

                    var opt = new ScriptOptionDefinition
                    {
                        Name = name,
                        Label = label,
                        Kind = kind,
                        DefaultValue = defVal,
                        Description = desc,
                        AllowCustom = allowCustom,
                        ArgTemplate = argTpl,
                        Choices = choices
                    };

                    if (byName.TryGetValue(name, out var existing))
                    {
                        int idx = results.IndexOf(existing);
                        if (idx >= 0) results[idx] = opt;
                    }
                    else
                    {
                        results.Add(opt);
                    }

                    byName[name] = opt;
                    lastOption = opt;
                    break;
                }

                case "choice":
                {
                    var attrs = ParseKeyValueAttributes(payload);
                    ScriptOptionDefinition? target = null;
                    if (attrs.TryGetValue("for", out string? forName) && !string.IsNullOrWhiteSpace(forName))
                        byName.TryGetValue(forName.Trim(), out target);
                    else if (attrs.TryGetValue("option", out string? optName) && !string.IsNullOrWhiteSpace(optName))
                        byName.TryGetValue(optName.Trim(), out target);
                    else
                        target = lastOption;

                    if (target is null) continue;
                    if (!attrs.TryGetValue("value", out string? rawVal)) continue;

                    string val = SanitizeOptionValue(rawVal);
                    if (string.IsNullOrEmpty(val)) continue;

                    string label = attrs.TryGetValue("label", out string? lbl) && !string.IsNullOrWhiteSpace(lbl)
                        ? lbl.Trim()
                        : val;
                    string desc = attrs.TryGetValue("desc", out string? d1) ? d1.Trim()
                        : (attrs.TryGetValue("description", out string? d2) ? d2.Trim() : string.Empty);

                    AddOrReplaceChoice(target.Choices, new ScriptOptionChoice
                    {
                        Value = val,
                        Label = label,
                        Description = desc
                    });

                    if (!explicitKind.Contains(target.Name))
                        target.Kind = ScriptOptionKind.Choice;
                    break;
                }

                case "option-json":
                {
                    var parsed = ParseJsonOptionObject(payload);
                    if (parsed is not null)
                    {
                        if (byName.TryGetValue(parsed.Name, out var existing))
                        {
                            int idx = results.IndexOf(existing);
                            if (idx >= 0) results[idx] = parsed;
                        }
                        else
                        {
                            results.Add(parsed);
                        }
                        byName[parsed.Name] = parsed;
                        lastOption = parsed;
                    }
                    break;
                }

                case "options-json":
                {
                    foreach (var parsed in ParseJsonOptionArray(payload))
                    {
                        if (byName.TryGetValue(parsed.Name, out var existing))
                        {
                            int idx = results.IndexOf(existing);
                            if (idx >= 0) results[idx] = parsed;
                        }
                        else
                        {
                            results.Add(parsed);
                        }
                        byName[parsed.Name] = parsed;
                        lastOption = parsed;
                    }
                    break;
                }
            }
        }

        // Finalize option kinds and fallback default values from script assignments
        foreach (var opt in results)
        {
            if (opt.Kind == ScriptOptionKind.Choice && opt.Choices.Count == 0 && !explicitKind.Contains(opt.Name))
            {
                opt.Kind = ScriptOptionKind.Text;
            }

            if (string.IsNullOrWhiteSpace(opt.DefaultValue))
            {
                string? inferred = TryInferScriptDefaultAssignment(lines, opt.Name);
                if (!string.IsNullOrWhiteSpace(inferred))
                {
                    opt.DefaultValue = SanitizeOptionValue(inferred);
                }
                else if (opt.Kind == ScriptOptionKind.Bool)
                {
                    opt.DefaultValue = "false";
                }
                else if (opt.Choices.Count > 0)
                {
                    opt.DefaultValue = opt.Choices[0].Value;
                }
            }

            if (opt.Kind == ScriptOptionKind.Bool)
            {
                opt.DefaultValue = ScriptOptionDefinition.IsTruthy(opt.DefaultValue) ? "true" : "false";
            }
        }

        return results;
    }

    /// <summary>
    /// Extracts the remote script path referenced by a launcher's working directory and effective command.
    /// Returns <see langword="null"/> if the command does not reference a known text script extension.
    /// </summary>
    public static string? ExtractScriptFilePath(string? workingDirectory, string? effectiveCommand)
    {
        if (string.IsNullOrWhiteSpace(effectiveCommand))
            return null;

        var m = ScriptFileTokenRegex().Match(effectiveCommand);
        if (!m.Success)
            return null;

        string token = m.Groups[1].Success ? m.Groups[1].Value
            : (m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value);
        token = token.Trim();
        if (string.IsNullOrWhiteSpace(token) || token.Contains("{script}", StringComparison.OrdinalIgnoreCase))
            return null;

        // Already an absolute or tilde-anchored path
        if (token.StartsWith("/", StringComparison.Ordinal) ||
            token.StartsWith("~/", StringComparison.Ordinal) ||
            token.StartsWith("~\\", StringComparison.Ordinal) ||
            token.StartsWith("\\\\", StringComparison.Ordinal) ||
            (token.Length >= 3 && char.IsLetter(token[0]) && token[1] == ':' && (token[2] == '\\' || token[2] == '/')))
        {
            return token;
        }

        while (token.StartsWith("./", StringComparison.Ordinal) || token.StartsWith(".\\", StringComparison.Ordinal))
            token = token[2..];

        string dir = string.IsNullOrWhiteSpace(workingDirectory) ? "~" : workingDirectory.Trim();
        bool useBackslash = dir.Contains('\\', StringComparison.Ordinal) && !dir.StartsWith("~/", StringComparison.Ordinal);
        char sep = useBackslash ? '\\' : '/';
        string normDir = dir.TrimEnd('/', '\\');
        string normToken = useBackslash ? token.Replace('/', '\\') : token.Replace('\\', '/');
        return $"{normDir}{sep}{normToken}";
    }

    public static string GetEffectiveOptionValue(ManagedScriptService service, ScriptOptionDefinition option)
    {
        if (service.OptionValues is { Count: > 0 })
        {
            foreach (var kv in service.OptionValues)
            {
                if (kv.Key.Equals(option.Name, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value))
                    return SanitizeOptionValue(kv.Value);
            }
        }

        if (!string.IsNullOrWhiteSpace(option.DefaultValue))
            return SanitizeOptionValue(option.DefaultValue);

        if (option.Kind == ScriptOptionKind.Bool)
            return "false";

        return option.Choices.FirstOrDefault()?.Value ?? string.Empty;
    }

    public static void SetOptionValue(ManagedScriptService service, string optionName, string value)
    {
        if (!IsValidOptionName(optionName)) return;
        service.OptionValues ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Remove any existing key that differs only by casing
        string? existingKey = service.OptionValues.Keys.FirstOrDefault(k => k.Equals(optionName, StringComparison.OrdinalIgnoreCase));
        if (existingKey is not null && !existingKey.Equals(optionName, StringComparison.Ordinal))
            service.OptionValues.Remove(existingKey);

        service.OptionValues[optionName] = SanitizeOptionValue(value);
    }

    public static Dictionary<string, string> ResolveLaunchOptions(ManagedScriptService service)
    {
        var resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (service.DetectedOptions is { Count: > 0 })
        {
            foreach (var opt in service.DetectedOptions)
            {
                if (!IsValidOptionName(opt.Name)) continue;
                string val = GetEffectiveOptionValue(service, opt);
                if (!string.IsNullOrEmpty(val))
                    resolved[opt.Name] = val;
            }
        }

        if (service.OptionValues is { Count: > 0 })
        {
            foreach (var kv in service.OptionValues)
            {
                if (!IsValidOptionName(kv.Key)) continue;
                if (resolved.ContainsKey(kv.Key)) continue;
                string val = SanitizeOptionValue(kv.Value);
                if (!string.IsNullOrEmpty(val))
                    resolved[kv.Key] = val;
            }
        }

        return resolved;
    }

    public static string BuildLinuxEnvExports(IReadOnlyDictionary<string, string> options)
    {
        if (options.Count == 0) return string.Empty;
        var sb = new StringBuilder();
        foreach (var kv in options)
        {
            if (!IsValidOptionName(kv.Key)) continue;
            string safeVal = SanitizeOptionValue(kv.Value);
            string escaped = PowerController.EscapeBashSingleQuoted(safeVal);
            sb.Append("export ").Append(kv.Key).Append("='").Append(escaped).Append("'\n");
        }
        return sb.ToString();
    }

    public static List<string> BuildWindowsBatchEnvLines(IReadOnlyDictionary<string, string> options)
    {
        var lines = new List<string>();
        foreach (var kv in options)
        {
            if (!IsValidOptionName(kv.Key)) continue;
            string safeVal = SanitizeOptionValue(kv.Value)
                .Replace("\"", string.Empty, StringComparison.Ordinal)
                .Replace("%", "%%", StringComparison.Ordinal);
            lines.Add($"set \"{kv.Key}={safeVal}\"");
        }
        return lines;
    }

    public static string AppendCliOptionArgs(string baseCommand, ManagedScriptService service, bool isLinux)
    {
        if (string.IsNullOrWhiteSpace(baseCommand) || service.DetectedOptions is not { Count: > 0 })
            return baseCommand;

        var sb = new StringBuilder(baseCommand.TrimEnd());
        foreach (var opt in service.DetectedOptions)
        {
            if (string.IsNullOrWhiteSpace(opt.ArgTemplate) || !IsSafeArgTemplate(opt.ArgTemplate))
                continue;

            string val = GetEffectiveOptionValue(service, opt);
            if (opt.Kind == ScriptOptionKind.Bool && !opt.ArgTemplate.Contains("{value}", StringComparison.OrdinalIgnoreCase))
            {
                if (ScriptOptionDefinition.IsTruthy(val))
                    sb.Append(' ').Append(opt.ArgTemplate.Trim());
                continue;
            }

            if (string.IsNullOrWhiteSpace(val)) continue;

            string quoted = isLinux
                ? $"'{PowerController.EscapeBashSingleQuoted(val)}'"
                : $"\"{val.Replace("\"", string.Empty, StringComparison.Ordinal)}\"";

            string expanded = opt.ArgTemplate.Contains("{value}", StringComparison.OrdinalIgnoreCase)
                ? opt.ArgTemplate.Replace("{value}", quoted, StringComparison.OrdinalIgnoreCase)
                : $"{opt.ArgTemplate.Trim()} {quoted}";
            sb.Append(' ').Append(expanded);
        }

        return sb.ToString();
    }

    public static string? TryInferRunningOptionValue(ScriptOptionDefinition option, RemoteScriptServiceStatus? live)
    {
        if (live is null || !live.Running)
            return null;

        if (live.AppliedOptionValues is { Count: > 0 })
        {
            foreach (var kv in live.AppliedOptionValues)
            {
                if (kv.Key.Equals(option.Name, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value))
                    return SanitizeOptionValue(kv.Value);
            }
        }

        // Generic live telemetry fallback for context-size options when process was started externally
        if (live.ContextLength > 0 && IsContextLikeOption(option))
        {
            foreach (var choice in option.Choices)
            {
                if (TryParseTokenCount(choice.Value, out int tokens) && tokens == live.ContextLength)
                    return choice.Value;
            }

            return live.ContextLength % 1024 == 0
                ? $"{live.ContextLength / 1024}k"
                : live.ContextLength.ToString();
        }

        return null;
    }

    public static bool HasPendingOptionChanges(
        ManagedScriptService service,
        RemoteScriptServiceStatus? live,
        IReadOnlyDictionary<string, string>? sessionBaseline = null)
    {
        if (live is null || !live.Running || service.DetectedOptions is not { Count: > 0 })
            return false;

        foreach (var opt in service.DetectedOptions)
        {
            string selected = GetEffectiveOptionValue(service, opt);
            string? running = TryInferRunningOptionValue(opt, live);
            if (running is null && sessionBaseline is not null)
            {
                foreach (var kv in sessionBaseline)
                {
                    if (kv.Key.Equals(opt.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        running = kv.Value;
                        break;
                    }
                }
            }

            if (running is not null && !ValuesEquivalent(opt, selected, running))
                return true;
        }

        return false;
    }

    public static bool ValuesEquivalent(ScriptOptionDefinition option, string? a, string? b)
    {
        string sa = SanitizeOptionValue(a);
        string sb = SanitizeOptionValue(b);

        if (option.Kind == ScriptOptionKind.Bool)
            return ScriptOptionDefinition.IsTruthy(sa) == ScriptOptionDefinition.IsTruthy(sb);

        if (sa.Equals(sb, StringComparison.OrdinalIgnoreCase))
            return true;

        if (IsContextLikeOption(option) && TryParseTokenCount(sa, out int ta) && TryParseTokenCount(sb, out int tb))
            return ta == tb;

        return false;
    }

    /// <summary>
    /// Synchronizes freshly scanned <c>@pccontrol</c> metadata from a status refresh onto a
    /// <see cref="ManagedScriptService"/>. Returns <see langword="true"/> if persisted config changed.
    /// </summary>
    public static bool SyncDetectedOptions(ManagedScriptService service, RemoteScriptServiceStatus live)
    {
        live.ParsedOptions = Parse(live.ScriptMetadataHeader);
        if (!live.ScriptMetadataScanned)
            return false;

        bool changed = false;
        if (!AreOptionListsEqual(service.DetectedOptions, live.ParsedOptions))
        {
            service.DetectedOptions = live.ParsedOptions;
            changed = true;
        }

        service.OptionValues ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // If the script is already running and the user hasn't picked a value yet for a newly discovered option,
        // seed it with the live running value so the UI reflects reality without a false "Restart to apply" badge.
        if (live.Running && service.DetectedOptions.Count > 0)
        {
            foreach (var opt in service.DetectedOptions)
            {
                bool hasStored = service.OptionValues.Keys.Any(k => k.Equals(opt.Name, StringComparison.OrdinalIgnoreCase));
                if (hasStored) continue;

                string? liveVal = TryInferRunningOptionValue(opt, live);
                if (!string.IsNullOrWhiteSpace(liveVal) && !ValuesEquivalent(opt, liveVal, opt.DefaultValue))
                {
                    SetOptionValue(service, opt.Name, liveVal);
                    changed = true;
                }
            }
        }

        return changed;
    }

    public static bool TryParseTokenCount(string? raw, out int tokens)
    {
        tokens = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim().ToLowerInvariant().Replace(",", string.Empty, StringComparison.Ordinal).Replace("_", string.Empty, StringComparison.Ordinal);
        if (s.EndsWith('k') && int.TryParse(s[..^1], out int k) && k > 0 && k <= 65536)
        {
            tokens = k * 1024;
            return true;
        }
        if (int.TryParse(s, out int n) && n > 0)
        {
            tokens = n;
            return true;
        }
        return false;
    }

    public static bool IsContextLikeOption(ScriptOptionDefinition option) =>
        option.Name.Contains("CTX", StringComparison.OrdinalIgnoreCase) ||
        option.Name.Contains("CONTEXT", StringComparison.OrdinalIgnoreCase);

    public static string HumanizeOptionName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Option";
        string[] parts = name.Split(['_', '-'], StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            string p = parts[i];
            parts[i] = p.Length == 1
                ? p.ToUpperInvariant()
                : char.ToUpperInvariant(p[0]) + p[1..].ToLowerInvariant();
        }
        return string.Join(' ', parts);
    }

    private static bool IsSafeArgTemplate(string tpl) =>
        !string.IsNullOrWhiteSpace(tpl) && tpl.Length <= 128 && SafeArgTemplateRegex().IsMatch(tpl);

    private static ScriptOptionKind ParseKind(string? raw) => (raw ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "bool" or "boolean" or "toggle" or "switch" => ScriptOptionKind.Bool,
        "text" or "string" or "number" or "int" => ScriptOptionKind.Text,
        _ => ScriptOptionKind.Choice
    };

    private static Dictionary<string, string> ParseKeyValueAttributes(string input)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int i = 0;
        int n = input.Length;

        while (i < n)
        {
            while (i < n && char.IsWhiteSpace(input[i])) i++;
            if (i >= n) break;

            int keyStart = i;
            while (i < n && input[i] != '=' && !char.IsWhiteSpace(input[i])) i++;
            string key = input[keyStart..i].Trim();
            if (string.IsNullOrEmpty(key)) break;

            while (i < n && char.IsWhiteSpace(input[i])) i++;
            if (i >= n || input[i] != '=')
            {
                dict[key] = "true";
                continue;
            }
            i++; // consume '='
            while (i < n && char.IsWhiteSpace(input[i])) i++;

            if (i >= n)
            {
                dict[key] = string.Empty;
                break;
            }

            if (input[i] is '"' or '\'')
            {
                char quote = input[i++];
                var sb = new StringBuilder();
                while (i < n && input[i] != quote)
                {
                    if (input[i] == '\\' && i + 1 < n && (input[i + 1] == quote || input[i + 1] == '\\'))
                    {
                        sb.Append(input[i + 1]);
                        i += 2;
                    }
                    else
                    {
                        sb.Append(input[i++]);
                    }
                }
                if (i < n && input[i] == quote) i++;
                dict[key] = sb.ToString();
            }
            else
            {
                int valStart = i;
                while (i < n && !char.IsWhiteSpace(input[i])) i++;
                dict[key] = input[valStart..i];
            }
        }

        return dict;
    }

    private static List<ScriptOptionChoice> ParseInlineChoices(string raw)
    {
        var list = new List<ScriptOptionChoice>();
        char sep = raw.Contains(';', StringComparison.Ordinal) ? ';'
            : (raw.Contains('|', StringComparison.Ordinal) ? '|' : ',');

        foreach (string part in raw.Split(sep, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int colon = part.IndexOf(':');
            string val = colon >= 0 ? part[..colon].Trim() : part.Trim();
            string lbl = colon >= 0 ? part[(colon + 1)..].Trim() : val;
            val = SanitizeOptionValue(val);
            if (string.IsNullOrEmpty(val)) continue;
            AddOrReplaceChoice(list, new ScriptOptionChoice
            {
                Value = val,
                Label = string.IsNullOrWhiteSpace(lbl) ? val : lbl
            });
        }
        return list;
    }

    private static void AddOrReplaceChoice(List<ScriptOptionChoice> choices, ScriptOptionChoice item)
    {
        int idx = choices.FindIndex(c => c.Value.Equals(item.Value, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0) choices[idx] = item;
        else choices.Add(item);
    }

    private static ScriptOptionDefinition? ParseJsonOptionObject(string json)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            return ParseJsonElement(doc.RootElement);
        }
        catch
        {
            return null;
        }
    }

    private static List<ScriptOptionDefinition> ParseJsonOptionArray(string json)
    {
        var list = new List<ScriptOptionDefinition>();
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    var opt = ParseJsonElement(el);
                    if (opt is not null) list.Add(opt);
                }
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                var opt = ParseJsonElement(doc.RootElement);
                if (opt is not null) list.Add(opt);
            }
        }
        catch { }
        return list;
    }

    private static ScriptOptionDefinition? ParseJsonElement(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        string? name = GetJsonString(el, "name");
        if (!IsValidOptionName(name)) return null;

        string label = GetJsonString(el, "label") ?? HumanizeOptionName(name!);
        string? typeStr = GetJsonString(el, "type") ?? GetJsonString(el, "kind");
        string defVal = SanitizeOptionValue(GetJsonString(el, "default") ?? GetJsonString(el, "defaultValue") ?? string.Empty);
        string desc = GetJsonString(el, "desc") ?? GetJsonString(el, "description") ?? string.Empty;
        string argTpl = GetJsonString(el, "arg") ?? GetJsonString(el, "argTemplate") ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(argTpl) && !IsSafeArgTemplate(argTpl))
            argTpl = string.Empty;

        bool allowCustom = GetJsonBool(el, "custom") || GetJsonBool(el, "allowCustom");

        var choices = new List<ScriptOptionChoice>();
        if (TryGetJsonPropertyCI(el, "choices", out JsonElement choicesEl) && choicesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in choicesEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    string v = SanitizeOptionValue(item.GetString());
                    if (!string.IsNullOrEmpty(v))
                        AddOrReplaceChoice(choices, new ScriptOptionChoice { Value = v, Label = v });
                }
                else if (item.ValueKind == JsonValueKind.Object)
                {
                    string v = SanitizeOptionValue(GetJsonString(item, "value"));
                    if (string.IsNullOrEmpty(v)) continue;
                    string l = GetJsonString(item, "label") ?? v;
                    string d = GetJsonString(item, "desc") ?? GetJsonString(item, "description") ?? string.Empty;
                    AddOrReplaceChoice(choices, new ScriptOptionChoice { Value = v, Label = l, Description = d });
                }
            }
        }

        ScriptOptionKind kind = !string.IsNullOrWhiteSpace(typeStr)
            ? ParseKind(typeStr)
            : (choices.Count > 0 ? ScriptOptionKind.Choice : ScriptOptionKind.Text);

        return new ScriptOptionDefinition
        {
            Name = name!.Trim(),
            Label = label.Trim(),
            Kind = kind,
            DefaultValue = defVal,
            Description = desc.Trim(),
            AllowCustom = allowCustom,
            ArgTemplate = argTpl.Trim(),
            Choices = choices
        };
    }

    private static string? GetJsonString(JsonElement obj, string propName)
    {
        if (!TryGetJsonPropertyCI(obj, propName, out var el)) return null;
        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString(),
            JsonValueKind.Number => el.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };
    }

    private static bool GetJsonBool(JsonElement obj, string propName)
    {
        if (!TryGetJsonPropertyCI(obj, propName, out var el)) return false;
        return el.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.String => ScriptOptionDefinition.IsTruthy(el.GetString()),
            _ => false
        };
    }

    private static bool TryGetJsonPropertyCI(JsonElement obj, string name, out JsonElement val)
    {
        foreach (var p in obj.EnumerateObject())
        {
            if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                val = p.Value;
                return true;
            }
        }
        val = default;
        return false;
    }

    private static string? TryInferScriptDefaultAssignment(string[] lines, string name)
    {
        string esc = Regex.Escape(name);
        var bashEnvDefault = new Regex($@"^(?:export\s+)?{esc}\s*=\s*[""']?\$\{{{esc}:-([^}}""']+)[""']?\}}[""']?", RegexOptions.None);
        var bashLiteral = new Regex($@"^(?:export\s+)?{esc}\s*=\s*[""']?([^""'\s#;]+)[""']?", RegexOptions.None);
        var batchSet = new Regex($@"^set\s+""?{esc}=([^""\r\n&|]+)""?", RegexOptions.IgnoreCase);
        var psAssign = new Regex($@"^\${esc}\s*=\s*[""']?([^""'\r\n#]+)[""']?", RegexOptions.IgnoreCase);

        foreach (string raw in lines)
        {
            string t = raw.Trim();
            if (string.IsNullOrEmpty(t) || t.StartsWith('#') || t.StartsWith("::", StringComparison.Ordinal) || t.StartsWith("//", StringComparison.Ordinal))
                continue;

            var m1 = bashEnvDefault.Match(t);
            if (m1.Success) return m1.Groups[1].Value.Trim();

            var m2 = batchSet.Match(t);
            if (m2.Success) return m2.Groups[1].Value.Trim();

            var m3 = psAssign.Match(t);
            if (m3.Success && !m3.Groups[1].Value.Contains('$')) return m3.Groups[1].Value.Trim();

            var m4 = bashLiteral.Match(t);
            if (m4.Success && !m4.Groups[1].Value.Contains('$')) return m4.Groups[1].Value.Trim();
        }

        return null;
    }

    private static bool AreOptionListsEqual(List<ScriptOptionDefinition>? a, List<ScriptOptionDefinition>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null || a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            var x = a[i];
            var y = b[i];
            if (!string.Equals(x.Name, y.Name, StringComparison.Ordinal) ||
                !string.Equals(x.Label, y.Label, StringComparison.Ordinal) ||
                x.Kind != y.Kind ||
                !string.Equals(x.DefaultValue, y.DefaultValue, StringComparison.Ordinal) ||
                !string.Equals(x.Description, y.Description, StringComparison.Ordinal) ||
                x.AllowCustom != y.AllowCustom ||
                !string.Equals(x.ArgTemplate, y.ArgTemplate, StringComparison.Ordinal) ||
                x.Choices.Count != y.Choices.Count)
                return false;

            for (int j = 0; j < x.Choices.Count; j++)
            {
                if (!string.Equals(x.Choices[j].Value, y.Choices[j].Value, StringComparison.Ordinal) ||
                    !string.Equals(x.Choices[j].Label, y.Choices[j].Label, StringComparison.Ordinal) ||
                    !string.Equals(x.Choices[j].Description, y.Choices[j].Description, StringComparison.Ordinal))
                    return false;
            }
        }
        return true;
    }
}
