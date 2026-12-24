using System.Text.RegularExpressions;

namespace PcControl.Protocol;

/// <summary>
/// Pure, zero-dependency parsers and UEFI boot-order helpers for both Linux <c>efibootmgr -v</c>
/// and Windows <c>bcdedit /enum firmware</c> (or <c>bcdedit /enum {fwbootmgr}</c>).
/// </summary>
public static partial class BootOrderParser
{
    [GeneratedRegex(@"^BootCurrent:\s*([0-9A-Fa-f]{4})\b", RegexOptions.IgnoreCase)]
    private static partial Regex EfiBootCurrentRegex();

    [GeneratedRegex(@"^BootNext:\s*([0-9A-Fa-f]{4})\b", RegexOptions.IgnoreCase)]
    private static partial Regex EfiBootNextRegex();

    [GeneratedRegex(@"^BootOrder:\s*(.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex EfiBootOrderRegex();

    [GeneratedRegex(@"^Boot([0-9A-Fa-f]{4})(\*?)\s+(.+)$")]
    private static partial Regex EfiBootEntryRegex();

    [GeneratedRegex(@"(?:^|\s)((?:HD|PciRoot|Acpi|VenHw|VenMedia|FvVol|FvFile|File|USB|Sata|NVMe|MAC|IPv4|IPv6|MemoryMapped|BBS)\([^\r\n]*)")]
    private static partial Regex EfiDevicePathFallbackRegex();

    [GeneratedRegex(@"^-{3,}\s*$")]
    private static partial Regex BcdDashLineRegex();

    [GeneratedRegex(@"\{[^{}\s]+\}")]
    private static partial Regex BcdTokenRegex();

    [GeneratedRegex(@"^[0-9A-Fa-f]{4}$")]
    private static partial Regex FourHexRegex();

    [GeneratedRegex(@"\bwindows\b", RegexOptions.IgnoreCase)]
    private static partial Regex WindowsLabelRegex();

    [GeneratedRegex(@"\b(ubuntu|debian|fedora|arch(?:\s+linux)?|linux|manjaro|opensuse|suse|pop!?_?os|mint|nixos|endeavouros|endeavour|cachyos|kali|rhel|red\s*hat|centos|rocky|almalinux|gentoo|alpine|void(?:\s+linux)?|bazzite|steamos|nobara|garuda|zorin|elementary|kubuntu|xubuntu|lubuntu|grub|systemd-boot|refind|linux\s+boot\s+manager)\b", RegexOptions.IgnoreCase)]
    private static partial Regex LinuxLabelRegex();

    [GeneratedRegex(@"(?:[/\\]efi[/\\](?:ubuntu|debian|fedora|arch|opensuse|nixos|pop|manjaro|endeavouros|cachyos|kali|mint|redhat|centos|rocky|almalinux|gentoo|alpine|void|bazzite|steamos|linux|nobara|garuda|zorin|systemd|refind)(?:[/\\]|$)|(?:shim|grub|systemd-boot|refind)[a-z0-9_\-]*\.efi|\bvmlinuz\b)", RegexOptions.IgnoreCase)]
    private static partial Regex LinuxPathRegex();

    [GeneratedRegex(@"(?:[/\\]efi[/\\]microsoft[/\\]boot(?:[/\\]|$)|bootmgfw\.efi|winload\.efi)", RegexOptions.IgnoreCase)]
    private static partial Regex WindowsPathRegex();

    /// <summary>
    /// Classifies a UEFI boot entry into <c>"Windows"</c>, <c>"Linux"</c>, or <c>"Other"</c>
    /// using its EFI loader path and human-readable label.
    /// </summary>
    public static string ClassifyBootEntryOs(string? label, string? path)
    {
        string normalizedPath = (path ?? string.Empty).Trim();
        string normalizedLabel = (label ?? string.Empty).Trim();

        // 1. Authoritative loader paths take precedence
        if (!string.IsNullOrEmpty(normalizedPath))
        {
            if (WindowsPathRegex().IsMatch(normalizedPath))
                return ProtocolConstants.OsWindows;

            if (LinuxPathRegex().IsMatch(normalizedPath))
                return ProtocolConstants.OsLinux;
        }

        // 2. Fall back to descriptive label matching
        if (!string.IsNullOrEmpty(normalizedLabel))
        {
            if (WindowsLabelRegex().IsMatch(normalizedLabel))
                return ProtocolConstants.OsWindows;

            if (LinuxLabelRegex().IsMatch(normalizedLabel))
                return ProtocolConstants.OsLinux;
        }

        return ProtocolConstants.OsOther;
    }

    /// <summary>
    /// Parses Linux <c>efibootmgr -v</c> (or plain <c>efibootmgr</c>) stdout into a structured <see cref="BootStateInfo"/>.
    /// </summary>
    public static BootStateInfo ParseEfiBootMgr(string? rawOutput, string currentOs = ProtocolConstants.OsLinux)
    {
        var state = new BootStateInfo
        {
            CurrentOs = string.IsNullOrWhiteSpace(currentOs) ? ProtocolConstants.OsLinux : currentOs.Trim()
        };

        if (string.IsNullOrWhiteSpace(rawOutput))
            return state;

        string normalized = rawOutput.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal);
        if (normalized.Contains("EFI variables are not supported", StringComparison.OrdinalIgnoreCase))
        {
            state.IsUefi = false;
            return state;
        }

        string bootCurrentId = string.Empty;
        string bootNextId = string.Empty;
        var bootOrder = new List<string>();
        var parsedEntries = new List<UefiBootEntry>();
        var entriesById = new Dictionary<string, UefiBootEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (string rawLine in normalized.Split('\n'))
        {
            string line = rawLine.TrimEnd();
            if (string.IsNullOrWhiteSpace(line))
                continue;

            Match curMatch = EfiBootCurrentRegex().Match(line);
            if (curMatch.Success)
            {
                bootCurrentId = curMatch.Groups[1].Value.ToUpperInvariant();
                continue;
            }

            Match nextMatch = EfiBootNextRegex().Match(line);
            if (nextMatch.Success)
            {
                bootNextId = nextMatch.Groups[1].Value.ToUpperInvariant();
                continue;
            }

            Match orderMatch = EfiBootOrderRegex().Match(line);
            if (orderMatch.Success)
            {
                bootOrder.Clear();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string token in orderMatch.Groups[1].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    string clean = NormalizeEfiEntryId(token);
                    if (FourHexRegex().IsMatch(clean) && seen.Add(clean))
                        bootOrder.Add(clean);
                }
                continue;
            }

            Match entryMatch = EfiBootEntryRegex().Match(line);
            if (entryMatch.Success)
            {
                string id = entryMatch.Groups[1].Value.ToUpperInvariant();
                bool isActive = entryMatch.Groups[2].Value == "*";
                string rest = entryMatch.Groups[3].Value;

                string label;
                string path;
                int tabIdx = rest.IndexOf('\t');
                if (tabIdx >= 0)
                {
                    label = rest[..tabIdx].Trim();
                    path = rest[(tabIdx + 1)..].Trim();
                }
                else
                {
                    Match dpMatch = EfiDevicePathFallbackRegex().Match(rest);
                    if (dpMatch.Success && dpMatch.Index > 0)
                    {
                        label = rest[..dpMatch.Index].Trim();
                        path = dpMatch.Groups[1].Value.Trim();
                    }
                    else
                    {
                        label = rest.Trim();
                        path = string.Empty;
                    }
                }

                var entry = new UefiBootEntry
                {
                    Id = id,
                    Label = label,
                    Path = path,
                    OsKind = ClassifyBootEntryOs(label, path),
                    IsActive = isActive
                };

                if (!entriesById.ContainsKey(id))
                {
                    entriesById[id] = entry;
                    parsedEntries.Add(entry);
                }
            }
        }

        state.IsUefi = parsedEntries.Count > 0 ||
                       bootOrder.Count > 0 ||
                       !string.IsNullOrEmpty(bootCurrentId);
        state.BootNextId = bootNextId;
        state.BootOrder = bootOrder;

        string stickyId = bootOrder.FirstOrDefault(id => entriesById.TryGetValue(id, out var e) && e.IsActive)
            ?? bootOrder.FirstOrDefault()
            ?? bootCurrentId;

        state.StickyDefaultId = stickyId;

        // Order entries by BootOrder priority first, followed by any remaining entries in appearance order
        var ordered = new List<UefiBootEntry>(parsedEntries.Count);
        var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string id in bootOrder)
        {
            if (entriesById.TryGetValue(id, out var entry) && added.Add(id))
                ordered.Add(entry);
        }
        foreach (var entry in parsedEntries)
        {
            if (added.Add(entry.Id))
                ordered.Add(entry);
        }

        foreach (var entry in ordered)
        {
            entry.IsCurrent = !string.IsNullOrEmpty(bootCurrentId) &&
                              entry.Id.Equals(bootCurrentId, StringComparison.OrdinalIgnoreCase);
            entry.IsDefault = !string.IsNullOrEmpty(stickyId) &&
                              entry.Id.Equals(stickyId, StringComparison.OrdinalIgnoreCase);
            entry.IsNext = !string.IsNullOrEmpty(bootNextId) &&
                           entry.Id.Equals(bootNextId, StringComparison.OrdinalIgnoreCase);
        }

        state.Entries = ordered;

        if (!string.IsNullOrEmpty(stickyId) && entriesById.TryGetValue(stickyId, out var stickyEntry))
        {
            state.StickyDefaultLabel = stickyEntry.Label;
            state.StickyDefaultOs = stickyEntry.OsKind;
        }

        return state;
    }

    /// <summary>
    /// Parses Windows <c>bcdedit /enum firmware</c> (or <c>bcdedit /enum {fwbootmgr}</c>) stdout
    /// into a structured <see cref="BootStateInfo"/>.
    /// </summary>
    public static BootStateInfo ParseBcdEditFirmware(string? rawOutput, string currentOs = ProtocolConstants.OsWindows)
    {
        var state = new BootStateInfo
        {
            CurrentOs = string.IsNullOrWhiteSpace(currentOs) ? ProtocolConstants.OsWindows : currentOs.Trim()
        };

        if (string.IsNullOrWhiteSpace(rawOutput))
            return state;

        string normalized = rawOutput.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal);
        string[] lines = normalized.Split('\n');

        var blocks = new List<BcdBlock>();
        BcdBlock? current = null;
        string? currentKey = null;

        for (int i = 0; i < lines.Length; i++)
        {
            string rawLine = lines[i].TrimEnd();
            string trimmed = rawLine.Trim();

            if (string.IsNullOrEmpty(trimmed))
            {
                currentKey = null;
                continue;
            }

            // Detect section header followed by dashed underline (e.g. "Firmware Boot Manager\n---------------------")
            if (i + 1 < lines.Length && BcdDashLineRegex().IsMatch(lines[i + 1].Trim()))
            {
                current = new BcdBlock(trimmed);
                blocks.Add(current);
                currentKey = null;
                i++; // skip underline
                continue;
            }

            if (BcdDashLineRegex().IsMatch(trimmed))
                continue;

            bool isContinuation = char.IsWhiteSpace(rawLine[0]);
            if (isContinuation)
            {
                if (current is not null && !string.IsNullOrEmpty(currentKey))
                    current.AddValue(currentKey, trimmed);
                continue;
            }

            int sep = FindFirstWhitespace(trimmed);
            if (sep <= 0)
            {
                // Standalone title or noise line
                continue;
            }

            string key = trimmed[..sep].Trim();
            string value = trimmed[sep..].Trim();

            if (key.Equals("identifier", StringComparison.OrdinalIgnoreCase))
            {
                if (current is null || current.HasKey("identifier"))
                {
                    current = new BcdBlock(string.Empty);
                    blocks.Add(current);
                }
            }
            else if (current is null)
            {
                current = new BcdBlock(string.Empty);
                blocks.Add(current);
            }

            currentKey = key;
            if (!string.IsNullOrEmpty(value))
                current.AddValue(key, value);
        }

        BcdBlock? fwMgr = blocks.FirstOrDefault(b =>
            b.GetSingle("identifier").Equals("{fwbootmgr}", StringComparison.OrdinalIgnoreCase));

        var bootOrder = new List<string>();
        string bootNextId = string.Empty;

        if (fwMgr is not null)
        {
            var seenOrder = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string rawVal in fwMgr.GetValues("displayorder"))
            {
                foreach (Match m in BcdTokenRegex().Matches(rawVal))
                {
                    string tok = m.Value.Trim();
                    if (seenOrder.Add(tok))
                        bootOrder.Add(tok);
                }
            }

            foreach (string rawVal in fwMgr.GetValues("bootsequence"))
            {
                Match m = BcdTokenRegex().Match(rawVal);
                if (m.Success)
                {
                    bootNextId = m.Value.Trim();
                    break;
                }
            }
        }

        var parsedEntries = new List<UefiBootEntry>();
        var entriesById = new Dictionary<string, UefiBootEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (var block in blocks)
        {
            string id = block.GetSingle("identifier");
            if (string.IsNullOrWhiteSpace(id) ||
                id.Equals("{fwbootmgr}", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string description = block.GetSingle("description");
            string path = block.GetSingle("path");
            string label = !string.IsNullOrWhiteSpace(description)
                ? description
                : (!string.IsNullOrWhiteSpace(block.Title) ? block.Title : id);

            string osKind = ClassifyBootEntryOs(label, path);
            if (osKind == ProtocolConstants.OsOther && id.Equals("{bootmgr}", StringComparison.OrdinalIgnoreCase))
                osKind = ProtocolConstants.OsWindows;

            var entry = new UefiBootEntry
            {
                Id = id,
                Label = label,
                Path = path,
                OsKind = osKind,
                IsActive = true
            };

            if (!entriesById.ContainsKey(id))
            {
                entriesById[id] = entry;
                parsedEntries.Add(entry);
            }
        }

        bool hasUefiSignals = fwMgr is not null ||
                              parsedEntries.Any(e =>
                                  e.Path.Contains(@"\EFI\", StringComparison.OrdinalIgnoreCase) ||
                                  e.Path.Contains("/EFI/", StringComparison.OrdinalIgnoreCase));

        state.IsUefi = hasUefiSignals;
        state.BootOrder = bootOrder;
        state.BootNextId = bootNextId;

        string stickyId = bootOrder.FirstOrDefault() ?? string.Empty;
        state.StickyDefaultId = stickyId;

        var ordered = new List<UefiBootEntry>(parsedEntries.Count);
        var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string id in bootOrder)
        {
            if (entriesById.TryGetValue(id, out var entry) && added.Add(id))
                ordered.Add(entry);
        }
        foreach (var entry in parsedEntries)
        {
            if (added.Add(entry.Id))
                ordered.Add(entry);
        }

        bool runningWindows = state.CurrentOs.Equals(ProtocolConstants.OsWindows, StringComparison.OrdinalIgnoreCase);
        foreach (var entry in ordered)
        {
            entry.IsCurrent = runningWindows && entry.Id.Equals("{bootmgr}", StringComparison.OrdinalIgnoreCase);
            entry.IsDefault = !string.IsNullOrEmpty(stickyId) &&
                              entry.Id.Equals(stickyId, StringComparison.OrdinalIgnoreCase);
            entry.IsNext = !string.IsNullOrEmpty(bootNextId) &&
                           entry.Id.Equals(bootNextId, StringComparison.OrdinalIgnoreCase);
        }

        state.Entries = ordered;

        if (!string.IsNullOrEmpty(stickyId))
        {
            if (entriesById.TryGetValue(stickyId, out var stickyEntry))
            {
                state.StickyDefaultLabel = stickyEntry.Label;
                state.StickyDefaultOs = stickyEntry.OsKind;
            }
            else if (stickyId.Equals("{bootmgr}", StringComparison.OrdinalIgnoreCase))
            {
                state.StickyDefaultLabel = "Windows Boot Manager";
                state.StickyDefaultOs = ProtocolConstants.OsWindows;
            }
        }

        return state;
    }

    /// <summary>
    /// Builds a new comma-separated <c>efibootmgr -o</c> boot order string with <paramref name="targetId"/>
    /// placed first while preserving the relative order of all remaining unique entries.
    /// </summary>
    public static string BuildNewEfiBootOrder(IEnumerable<string> currentOrder, string targetId)
    {
        var reordered = ReorderBootList(currentOrder, targetId);
        return string.Join(',', reordered);
    }

    /// <summary>
    /// Convenience overload accepting a comma-separated <c>BootOrder</c> string (e.g. <c>"0002,0001,0003"</c>).
    /// </summary>
    public static string BuildNewEfiBootOrder(string? currentOrderCsv, string targetId)
    {
        IEnumerable<string> items = string.IsNullOrWhiteSpace(currentOrderCsv)
            ? []
            : currentOrderCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return BuildNewEfiBootOrder(items, targetId);
    }

    /// <summary>
    /// Returns a deduplicated boot ID list with <paramref name="targetId"/> placed first.
    /// </summary>
    public static List<string> ReorderBootList(IEnumerable<string>? currentOrder, string targetId)
    {
        string normalizedTarget = NormalizeEfiEntryId(targetId);
        if (string.IsNullOrWhiteSpace(normalizedTarget))
            throw new ArgumentException("Target UEFI boot entry ID must not be empty.", nameof(targetId));

        var result = new List<string> { normalizedTarget };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { normalizedTarget };

        if (currentOrder is not null)
        {
            foreach (string raw in currentOrder)
            {
                string clean = NormalizeEfiEntryId(raw);
                if (!string.IsNullOrWhiteSpace(clean) && seen.Add(clean))
                    result.Add(clean);
            }
        }

        return result;
    }

    /// <summary>
    /// Resolves the best matching <see cref="UefiBootEntry"/> for a requested <paramref name="targetId"/>
    /// or <paramref name="targetOs"/> (<c>"Windows"</c> / <c>"Linux"</c>).
    /// </summary>
    public static UefiBootEntry? ResolveTargetEntry(BootStateInfo? state, string? targetOs, string? targetId = null)
    {
        if (state is null || state.Entries.Count == 0)
            return null;

        if (!string.IsNullOrWhiteSpace(targetId))
        {
            string normId = NormalizeEfiEntryId(targetId);
            var exact = state.Entries.FirstOrDefault(e =>
                NormalizeEfiEntryId(e.Id).Equals(normId, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
                return exact;
        }

        string normOs = DualBootMatcher.NormalizeOsKind(targetOs);
        if (string.IsNullOrEmpty(normOs))
            return null;

        var candidates = state.Entries
            .Where(e => e.OsKind.Equals(normOs, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (candidates.Count == 0)
            return null;

        return candidates
            .OrderByDescending(e => e.IsActive)
            .ThenByDescending(e => normOs.Equals(ProtocolConstants.OsWindows, StringComparison.OrdinalIgnoreCase)
                && (e.Id.Equals("{bootmgr}", StringComparison.OrdinalIgnoreCase)
                    || e.Path.Contains("bootmgfw.efi", StringComparison.OrdinalIgnoreCase)))
            .ThenByDescending(e => state.BootOrder.Any(id =>
                NormalizeEfiEntryId(id).Equals(NormalizeEfiEntryId(e.Id), StringComparison.OrdinalIgnoreCase)))
            .First();
    }

    private static string NormalizeEfiEntryId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        string trimmed = raw.Trim();
        if (trimmed.StartsWith("Boot", StringComparison.OrdinalIgnoreCase) &&
            trimmed.Length == 8 &&
            FourHexRegex().IsMatch(trimmed[4..]))
        {
            return trimmed[4..].ToUpperInvariant();
        }

        if (FourHexRegex().IsMatch(trimmed))
            return trimmed.ToUpperInvariant();

        return trimmed;
    }

    private static int FindFirstWhitespace(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            if (char.IsWhiteSpace(text[i]))
                return i;
        }
        return -1;
    }

    private sealed class BcdBlock(string title)
    {
        private readonly Dictionary<string, List<string>> _values = new(StringComparer.OrdinalIgnoreCase);

        public string Title { get; } = title;

        public void AddValue(string key, string value)
        {
            if (!_values.TryGetValue(key, out var list))
            {
                list = [];
                _values[key] = list;
            }
            list.Add(value);
        }

        public bool HasKey(string key) => _values.ContainsKey(key);

        public string GetSingle(string key) =>
            _values.TryGetValue(key, out var list) && list.Count > 0 ? list[0] : string.Empty;

        public IReadOnlyList<string> GetValues(string key) =>
            _values.TryGetValue(key, out var list) ? list : [];
    }
}
