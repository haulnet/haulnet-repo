using System.Linq;

namespace Haulnet;

/// <summary>Server names from the config, a server list or a status endpoint, made safe to store and show.</summary>
internal static class ServerName
{
    // Long enough for a descriptive community name; the region page shrinks, wraps and cuts what does not fit (#44).
    private const int MaxLength = 64;

    /// <summary>Makes a name safe for the config format and for display (no rich-text tags, short).</summary>
    public static string Clean(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "";
        }

        var chars = name!.Where(c => !char.IsControl(c) && c != ';' && c != '|' && c != '=' && c != '<' && c != '>').ToArray();
        var clean = new string(chars).Trim();
        return clean.Length > MaxLength ? clean.Substring(0, MaxLength).TrimEnd() : clean;
    }
}
