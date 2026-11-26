using System.Globalization;
using System.Text.RegularExpressions;

namespace AurSync.Updater;

internal static partial class PkgbuildParser
{
    [GeneratedRegex(@"^(\s*)([A-Za-z_][A-Za-z0-9_]*)=(.*)$")]
    private static partial Regex AssignmentRegex();

    internal static async Task<string?> ReadAssignmentAsync(FileInfo file, string key, CancellationToken cancellationToken)
    {
        var lines = await File.ReadAllLinesAsync(file.FullName, cancellationToken);
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                continue;
            }

            var match = AssignmentRegex().Match(line);
            if (!match.Success)
            {
                continue;
            }

            if (!string.Equals(match.Groups[2].Value, key, StringComparison.Ordinal))
            {
                continue;
            }

            return ParseValue(match.Groups[3].Value.Trim()).Value;
        }

        return null;
    }

    internal static bool ReplaceAssignment(List<string> lines, string key, string newValue)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            var raw = lines[i];
            var trimmed = raw.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                continue;
            }

            var match = AssignmentRegex().Match(raw);
            if (!match.Success)
            {
                continue;
            }

            if (!string.Equals(match.Groups[2].Value, key, StringComparison.Ordinal))
            {
                continue;
            }

            var (_, quote, suffix) = ParseValue(match.Groups[3].Value.Trim());

            var updated = $"{match.Groups[1].Value}{key}={quote}{newValue}{quote}{suffix}";
            var changed = !string.Equals(raw, updated, StringComparison.Ordinal);
            lines[i] = updated;
            return changed;
        }

        throw new InvalidOperationException($"Unable to find assignment for '{key}'");
    }

    internal static async Task WritePkgbuildVersionAsync(FileInfo file, string pkgver, CancellationToken cancellationToken)
    {
        var lines = (await File.ReadAllLinesAsync(file.FullName, cancellationToken)).ToList();
        var changedVer = ReplaceAssignment(lines, "pkgver", pkgver);
        var changedRel = ReplaceAssignment(lines, "pkgrel", "1");

        if (!changedVer && !changedRel)
        {
            return;
        }

        await File.WriteAllTextAsync(file.FullName, string.Join('\n', lines) + "\n", cancellationToken);
    }

    internal static async Task RefreshPkgMetadataAsync(DirectoryInfo packageDir, CancellationToken cancellationToken)
    {
        await ProcessRunner.RunAsync("updpkgsums", [], packageDir, captureStdout: false, cancellationToken);
        await WriteSrcinfoAsync(packageDir, cancellationToken);
    }

    /// <summary>
    /// Checks the sources against the checksums the PKGBUILD records. Upstream can replace a source under an
    /// unchanged version (a moved release tag, a re-uploaded asset), which leaves a published package unbuildable.
    /// Returns makepkg's output when the check fails, null when it passes.
    /// </summary>
    internal static async Task<string?> FindSourceMismatchAsync(DirectoryInfo packageDir, CancellationToken cancellationToken)
    {
        // Outside the package folder, so a check leaves nothing behind for a later step to pick up.
        var downloads = Directory.CreateTempSubdirectory("aursync-src-");
        try
        {
            await ProcessRunner.RunAsync("makepkg", ["--verifysource"], packageDir, captureStdout: false, cancellationToken,
                new Dictionary<string, string> { ["SRCDEST"] = downloads.FullName, ["BUILDDIR"] = downloads.FullName });
            return null;
        }
        catch (InvalidOperationException ex)
        {
            return ex.Message;
        }
        finally
        {
            downloads.Delete(recursive: true);
        }
    }

    /// <summary>
    /// Records the checksums of the current sources and bumps pkgrel, so installed copies see a new package.
    /// Returns false when the checksums already matched, which means the sources were not what failed.
    /// </summary>
    internal static async Task<bool> RefreshChecksumsAsync(DirectoryInfo packageDir, FileInfo pkgbuild, CancellationToken cancellationToken)
    {
        var before = await File.ReadAllTextAsync(pkgbuild.FullName, cancellationToken);
        await ProcessRunner.RunAsync("updpkgsums", [], packageDir, captureStdout: false, cancellationToken);
        var lines = (await File.ReadAllLinesAsync(pkgbuild.FullName, cancellationToken)).ToList();
        if (string.Equals(before, await File.ReadAllTextAsync(pkgbuild.FullName, cancellationToken), StringComparison.Ordinal))
        {
            return false;
        }

        var pkgrel = await ReadAssignmentAsync(pkgbuild, "pkgrel", cancellationToken);
        if (!int.TryParse(pkgrel, NumberStyles.None, CultureInfo.InvariantCulture, out var release))
        {
            throw new InvalidOperationException($"pkgrel '{pkgrel}' is not a whole number");
        }

        ReplaceAssignment(lines, "pkgrel", (release + 1).ToString(CultureInfo.InvariantCulture));
        await File.WriteAllTextAsync(pkgbuild.FullName, string.Join('\n', lines) + "\n", cancellationToken);
        await WriteSrcinfoAsync(packageDir, cancellationToken);
        return true;
    }

    private static async Task WriteSrcinfoAsync(DirectoryInfo packageDir, CancellationToken cancellationToken)
    {
        var srcinfo = await ProcessRunner.RunAsync("makepkg", ["--printsrcinfo"], packageDir, captureStdout: true, cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(packageDir.FullName, ".SRCINFO"), srcinfo, cancellationToken);
    }

    /// <summary>
    /// Parses a raw assignment right-hand side into the value, its quote style,
    /// and any trailing suffix (whitespace + comment) to preserve on rewrite.
    /// Quoted: value is the text inside the first matching quote pair.
    /// Unquoted: value ends at the first whitespace character (bash starts
    /// comments only at word boundaries, so "1.2.3#x" stays intact).
    /// </summary>
    internal static (string Value, string Quote, string Suffix) ParseValue(string raw)
    {
        if (raw.Length >= 2 && (raw[0] == '"' || raw[0] == '\''))
        {
            var closing = raw.IndexOf(raw[0], 1);
            if (closing > 0)
            {
                var quote = raw[0] == '"' ? "\"" : "'";
                return (raw[1..closing], quote, raw[(closing + 1)..]);
            }
        }

        for (var i = 0; i < raw.Length; i++)
        {
            if (char.IsWhiteSpace(raw[i]))
            {
                return (raw[..i], string.Empty, raw[i..]);
            }
        }

        return (raw, string.Empty, string.Empty);
    }
}
