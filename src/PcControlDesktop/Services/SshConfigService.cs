using System.IO;

namespace PcControlDesktop.Services;

public static class SshConfigService
{
    private static readonly HashSet<string> InteractiveShells = new(StringComparer.OrdinalIgnoreCase)
    {
        "pwsh", "pwsh.exe", "powershell", "powershell.exe",
        "bash", "sh", "zsh", "fish", "cmd", "cmd.exe"
    };

    public sealed record SshHostEntry(
        string Alias,
        string? HostName,
        string? User,
        int? Port,
        bool HasRemoteCommand,
        string? HostKeyAlias = null,
        string? RemoteCommand = null)
    {
        public bool IsActionShortcut => HasRemoteCommand && !IsInteractiveShellCommand(RemoteCommand);
    }

    public static bool IsInteractiveShellCommand(string? remoteCommand)
    {
        if (string.IsNullOrWhiteSpace(remoteCommand)) return false;
        string[] parts = remoteCommand.Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;
        string exe = Path.GetFileName(parts[0].Trim('"', '\''));
        if (!InteractiveShells.Contains(exe)) return false;
        if (parts.Length == 1) return true;
        return parts.Skip(1).All(a => a is "-l" or "--login" or "-i");
    }

    public static List<SshHostEntry> DiscoverHosts()
    {
        string configPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".ssh",
            "config");

        if (!File.Exists(configPath))
            return [];

        try
        {
            return ParseConfigLines(File.ReadLines(configPath));
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// Returns deduplicated primary host entries (one per SSH config Host block),
    /// prioritizing direct/interactive-shell hosts ahead of one-shot RemoteCommand shortcuts.
    /// </summary>
    public static List<SshHostEntry> DiscoverPrimaryHosts(bool includeActionShortcuts = false)
    {
        string configPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".ssh",
            "config");

        if (!File.Exists(configPath))
            return [];

        try
        {
            return ParsePrimaryHosts(File.ReadLines(configPath), includeActionShortcuts);
        }
        catch
        {
            return [];
        }
    }

    public static List<SshHostEntry> ParsePrimaryHosts(IEnumerable<string> lines, bool includeActionShortcuts = false)
    {
        var blocks = ParseConfigBlocks(lines);
        var seenAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var primaries = new List<SshHostEntry>();

        foreach (var block in blocks)
        {
            if (block.Count == 0) continue;
            var first = block[0];
            if (!includeActionShortcuts && first.IsActionShortcut) continue;
            if (seenAliases.Add(first.Alias))
                primaries.Add(first);
        }

        return primaries
            .OrderBy(e => e.IsActionShortcut ? 1 : 0)
            .ThenBy(e => e.HasRemoteCommand ? 1 : 0)
            .ThenBy(e => e.Alias.Contains('.') ? 1 : 0)
            .ThenBy(e => e.Alias, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static List<SshHostEntry> ParseConfigLines(IEnumerable<string> lines)
    {
        var entries = ParseConfigBlocks(lines).SelectMany(b => b).ToList();

        // Include all aliases (we override RemoteCommand=none automatically), prioritizing direct non-RemoteCommand aliases first
        return entries
            .GroupBy(e => e.Alias, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(e => e.HasRemoteCommand ? 1 : 0)
            .ThenBy(e => e.Alias.Contains('.') ? 1 : 0)
            .ThenBy(e => e.Alias, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static List<List<SshHostEntry>> ParseConfigBlocks(IEnumerable<string> lines)
    {
        var blocks = new List<List<SshHostEntry>>();
        List<string> currentAliases = [];
        string? hostName = null;
        string? user = null;
        int? port = null;
        string? hostKeyAlias = null;
        string? remoteCommand = null;

        void FlushBlock()
        {
            var blockEntries = new List<SshHostEntry>();
            bool hasRemoteCommand = !string.IsNullOrWhiteSpace(remoteCommand);
            foreach (string alias in currentAliases)
            {
                if (string.IsNullOrWhiteSpace(alias) || alias.Contains('*') || alias.Contains('?') || alias.StartsWith('!'))
                    continue;

                blockEntries.Add(new SshHostEntry(alias, hostName, user, port, hasRemoteCommand, hostKeyAlias, remoteCommand));
            }
            if (blockEntries.Count > 0)
                blocks.Add(blockEntries);

            currentAliases.Clear();
            hostName = null;
            user = null;
            port = null;
            hostKeyAlias = null;
            remoteCommand = null;
        }

        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#'))
                continue;

            int sep = line.IndexOfAny([' ', '\t', '=']);
            if (sep <= 0) continue;

            string key = line[..sep].Trim();
            string value = line[(sep + 1)..].Trim().TrimStart('=').Trim();

            if (key.Equals("Host", StringComparison.OrdinalIgnoreCase))
            {
                FlushBlock();
                currentAliases.AddRange(value.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries));
            }
            else if (key.Equals("HostName", StringComparison.OrdinalIgnoreCase))
            {
                hostName = value;
            }
            else if (key.Equals("User", StringComparison.OrdinalIgnoreCase))
            {
                user = value;
            }
            else if (key.Equals("Port", StringComparison.OrdinalIgnoreCase) && int.TryParse(value, out int p))
            {
                port = p;
            }
            else if (key.Equals("HostKeyAlias", StringComparison.OrdinalIgnoreCase))
            {
                hostKeyAlias = value;
            }
            else if (key.Equals("RemoteCommand", StringComparison.OrdinalIgnoreCase))
            {
                remoteCommand = value;
            }
        }

        FlushBlock();
        return blocks;
    }
}
