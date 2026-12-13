using System.Runtime.InteropServices;

namespace VardyParty.LocalService.Compute;

/// <summary>
/// Turns a configured path into the one spelling the sealed-store guard compares: device prefixes
/// (<c>\\?\</c>, <c>\\.\</c>) stripped, UNC roots refused, every symbolic link and junction followed
/// (so macOS <c>/var</c> is <c>/private/var</c>), and Windows 8.3 short names expanded to long names.
/// A path that cannot be canonicalised is reported as such and the caller treats it as unsafe.
/// </summary>
public static class ServicePathCanonicalizer
{
    private const int MaxLinkDepth = 32;

    /// <summary>
    /// The comparison for canonical paths: Windows and macOS file systems are case-insensitive by default
    /// (an APFS volume can be case-sensitive; refusing a differently cased spelling there is the safe side).
    /// </summary>
    public static StringComparison Comparison =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static bool TryCanonicalize(string path, out string canonical) =>
        TryCanonicalize(path, OperatingSystem.IsWindows(), out canonical);

    /// <param name="windowsRules">Apply the Windows rules (device prefixes, UNC, 8.3). Only meaningful on Windows.</param>
    internal static bool TryCanonicalize(string path, bool windowsRules, out string canonical)
    {
        canonical = "";
        try
        {
            var spelling = path;
            if (windowsRules)
            {
                if (!TryStripDevicePrefix(path, out spelling))
                {
                    return false;
                }

                // A device-prefixed name that is not a drive path (\\?\GLOBALROOT\Device\..., \\?\Volume{guid}\...)
                // would turn into a cwd-relative path in GetFullPath and pass the guard, so it is refused first.
                if (!string.Equals(spelling, path, StringComparison.Ordinal) && !IsDriveRooted(spelling))
                {
                    return false;
                }
            }

            var full = Path.GetFullPath(spelling);
            if (windowsRules && !IsDriveRooted(full))
            {
                // UNC (\\host\share, including \\localhost\C$): the same file can be reached under a name this
                // guard cannot compare, so the path is refused rather than guessed at.
                return false;
            }

            canonical = ResolveExisting(full, windowsRules, depth: 0);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Removes <c>\\?\</c>, <c>\\.\</c> and <c>\??\</c>; false for <c>\\?\UNC\...</c>.</summary>
    internal static bool TryStripDevicePrefix(string path, out string stripped)
    {
        stripped = path;
        var normalised = path.Replace('/', '\\');
        string[] prefixes = [@"\\?\", @"\\.\", @"\??\"];
        foreach (var prefix in prefixes)
        {
            if (!normalised.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var rest = normalised[prefix.Length..];
            if (rest.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            stripped = rest;
            return true;
        }

        return true;
    }

    private static bool IsDriveRooted(string full) =>
        full.Length >= 3 && char.IsAsciiLetter(full[0]) && full[1] == ':' && (full[2] == '\\' || full[2] == '/');

    private static string ResolveExisting(string full, bool windowsRules, int depth)
    {
        if (depth > MaxLinkDepth)
        {
            throw new IOException("Too many levels of symbolic links.");
        }

        var root = Path.GetPathRoot(full)!;
        var segments = full[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        var current = root;
        for (var i = 0; i < segments.Length; i++)
        {
            var next = Path.Combine(current, segments[i]);
            FileSystemInfo info = Directory.Exists(next) ? new DirectoryInfo(next) : new FileInfo(next);
            if (info.LinkTarget is not null)
            {
                var target = info.ResolveLinkTarget(returnFinalTarget: true) ?? throw new IOException("A link target could not be resolved.");
                current = ResolveExisting(Path.GetFullPath(target.FullName), windowsRules, depth + 1);
                continue;
            }

            if (!info.Exists)
            {
                // Nothing deeper exists yet (the profile file usually does not): keep the rest as spelled.
                return Path.Combine(current, string.Join(Path.DirectorySeparatorChar, segments[i..]));
            }

            current = windowsRules ? LongPath(next) : next;
        }

        return current;
    }

    private static string LongPath(string existingPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            return existingPath;
        }

        var buffer = new char[1024];
        var length = GetLongPathName(existingPath, buffer, buffer.Length);
        return length > 0 && length < buffer.Length ? new string(buffer, 0, (int)length) : existingPath;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetLongPathNameW")]
    private static extern uint GetLongPathName(string shortPath, [Out] char[] longPath, int bufferLength);
}
