using System.IO;

namespace PcControlDesktop.Services;

public static class SshConfigService
{
    public sealed record SshHostEntry(string Alias, string? HostName, string? User, int? Port, bool HasRemoteCommand);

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

    public static List<SshHostEntry> ParseConfigLines(IEnumerable<string> lines)
    {
        var entries = new List<SshHostEntry>();
        List<string> currentAliases = [];
        string? hostName = null;
        string? user = null;
        int? port = null;
        bool hasRemoteCommand = false;

        void FlushBlock()
        {
            foreach (string alias in currentAliases)
            {
                if (string.IsNullOrWhiteSpace(alias) || alias.Contains('*') || alias.Contains('?') || alias.StartsWith('!'))
                    continue;

                entries.Add(new SshHostEntry(alias, hostName, user, port, hasRemoteCommand));
            }

            currentAliases.Clear();
            hostName = null;
            user = null;
            port = null;
            hasRemoteCommand = false;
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
            else if (key.Equals("RemoteCommand", StringComparison.OrdinalIgnoreCase))
            {
                hasRemoteCommand = true;
            }
        }

        FlushBlock();

        // Include all aliases (we override RemoteCommand=none automatically), prioritizing direct non-RemoteCommand aliases first
        return entries
            .GroupBy(e => e.Alias, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(e => e.HasRemoteCommand ? 1 : 0)
            .ThenBy(e => e.Alias.Contains('.') ? 1 : 0)
            .ThenBy(e => e.Alias, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
