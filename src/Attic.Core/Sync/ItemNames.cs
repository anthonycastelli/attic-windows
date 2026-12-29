using System.Text;

namespace Attic.Core.Sync;

/// <summary>Name rules shared with the server and the other apps, and what Windows adds.</summary>
public static class ItemNames
{
    /// <summary>Files that never sync: the shared list, and Windows and Office's own litter.</summary>
    public static bool IsIgnored(string name) =>
        name is ".DS_Store" or ".TemporaryItems" or ".attic"
        || name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase)
        || name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("._", StringComparison.Ordinal)
        || name.StartsWith("~$", StringComparison.Ordinal)
        || name.StartsWith(".~", StringComparison.Ordinal)
        || (name.StartsWith('~') && name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));

    /// <summary>"Report.docx" → "Report (DESKTOP conflicted copy).docx"</summary>
    public static string ConflictedCopy(string name, string device)
    {
        var suffix = $" ({device} conflicted copy)";
        var dot = name.LastIndexOf('.');
        return dot <= 0 ? name + suffix : name[..dot] + suffix + name[dot..];
    }

    /// <summary>The name to use on this PC for a server name. Characters Windows doesn't allow
    /// become their full-width look-alikes, so the file still opens and reads the same. The
    /// server keeps its own name: see <see cref="ItemRecord.LocalName"/>.</summary>
    public static string ToLocal(string name)
    {
        var text = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            text.Append(c switch
            {
                // ! to ~ have full-width forms at the same distance, 0xFEE0 up.
                '<' or '>' or ':' or '"' or '|' or '?' or '*' or '\\' or '/' => (char)(c + 0xFEE0),
                < ' ' => (char)(c + 0x2400),
                _ => c,
            });
        }
        // Windows drops a trailing dot or space.
        if (text.Length > 0 && text[^1] == '.') text[^1] = '\uFF0E';
        if (text.Length > 0 && text[^1] == ' ') text[^1] = '\u2420';
        var result = text.ToString();
        var stem = result.Split('.')[0].TrimEnd(' ');
        return IsReserved(stem) ? stem + "_" + result[stem.Length..] : result;
    }

    private static bool IsReserved(string stem) =>
        stem.ToUpperInvariant() is "CON" or "PRN" or "AUX" or "NUL"
        || (stem.Length == 4 && stem[3] is >= '1' and <= '9'
            && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)));

    /// <summary>A local name nothing else in the folder has: the server may hold "Notes" and
    /// "notes" side by side, which Windows can't.</summary>
    public static string Unique(string name, Func<string, bool> isTaken)
    {
        if (!isTaken(name)) return name;
        var dot = name.LastIndexOf('.');
        var (stem, extension) = dot <= 0 ? (name, "") : (name[..dot], name[dot..]);
        for (var number = 2; ; number++)
        {
            var candidate = $"{stem} ({number}){extension}";
            if (!isTaken(candidate)) return candidate;
        }
    }
}

/// <summary>Paths inside the Attic folder: relative, separated by /, with "" for the top.</summary>
public static class RelativePath
{
    public static string Join(string parent, string name) => parent.Length == 0 ? name : parent + "/" + name;
    public static string Name(string path) => path[(path.LastIndexOf('/') + 1)..];
    public static string Parent(string path) => path.LastIndexOf('/') is >= 0 and var slash ? path[..slash] : "";
    public static int Depth(string path) => path.Length == 0 ? 0 : path.Count(c => c == '/') + 1;
    public static bool AnyPart(string path, Func<string, bool> matches) => path.Split('/').Any(matches);
}
