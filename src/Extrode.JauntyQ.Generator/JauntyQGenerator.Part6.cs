using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Extrode.JauntyQ.Schema;
using Extrode.JauntyQ.SqlParser;
using Extrode.JauntyQ.SqlParser.IR;
using Extrode.JauntyQ.SqlParser.Tokens;

namespace Extrode.JauntyQ.Generator;

public partial class JauntyQGenerator : IIncrementalGenerator
{
    /// <summary>
    /// Computes the common directory prefix across all SQL file paths.
    /// This identifies the root SQL folder so we can extract entity subfolder names.
    /// Uses the grandparent directory of each file (parent-of-parent) to avoid
    /// swallowing the entity subfolder when all files share the same entity.
    /// When every path lies under <paramref name="projectDir"/>, the rule runs on
    /// project-relative paths: an absolute root-level file's grandparent is never
    /// empty, so without this it would drag the prefix up one folder.
    /// </summary>
    internal static string ComputeCommonDirectoryPrefix(ImmutableArray<string> paths, string? projectDir = null)
    {
        if (paths.IsEmpty)
            return "";

        if (!string.IsNullOrWhiteSpace(projectDir))
        {
            string root = projectDir!.Replace('\\', '/').TrimEnd('/') + "/";
            var relative = ImmutableArray.CreateBuilder<string>(paths.Length);
            foreach (var path in paths)
            {
                string normalized = path.Replace('\\', '/');
                if (!normalized.StartsWith(root, System.StringComparison.OrdinalIgnoreCase))
                    break;
                relative.Add(normalized.Substring(root.Length));
            }
            if (relative.Count == paths.Length)
            {
                // Every file at most one folder below the project: the project
                // folder is the root and those folders are entity folders, as
                // the grandparent rule gives for the absolute paths. The
                // shared-parent rule below would instead promote a lone folder
                // to root and flip it back whenever a sibling folder appears.
                var relativePaths = relative.MoveToImmutable();
                foreach (var r in relativePaths)
                {
                    if (DirOf(DirOf(r)).Length > 0)
                        return root + ComputeCommonDirectoryPrefix(relativePaths);
                }
                return root;
            }
        }

        // Collect grandparent directories (go up 2 levels from the file).
        // For files like "db/Products/GetAll.sql", grandparent = "db".
        // For root-level files like "db/GetOrphaned.sql", grandparent = "" (empty).
        // We use grandparents so the common prefix doesn't include the entity folder.
        var dirs = new System.Collections.Generic.List<string>();
        foreach (var path in paths)
        {
            dirs.Add(DirOf(DirOf(path)));
        }

        // Filter to non-empty grandparents (files with entity subfolders).
        // Root-level files (grandparent empty) shouldn't affect the common prefix.
        var nonEmpty = new System.Collections.Generic.List<string>();
        foreach (var d in dirs)
        {
            if (d.Length > 0)
                nonEmpty.Add(d);
        }

        if (nonEmpty.Count == 0)
        {
            // ALL files are at most 1 folder deep — use the direct parent as root
            // when they share it; otherwise those parents are entity folders.
            string firstDir = DirOf(paths[0]);
            foreach (var path in paths)
            {
                if (!string.Equals(DirOf(path), firstDir, System.StringComparison.OrdinalIgnoreCase))
                    return "";
            }
            if (firstDir.Length > 0 && !firstDir.EndsWith("/"))
                firstDir += "/";
            return firstDir;
        }

        // Compute common prefix across non-empty grandparent directories
        string prefix = nonEmpty[0];
        for (int i = 1; i < nonEmpty.Count; i++)
        {
            string dir = nonEmpty[i];
            int len = System.Math.Min(prefix.Length, dir.Length);
            int matchEnd = 0;
            int j;
            for (j = 0; j < len; j++)
            {
                if (char.ToLowerInvariant(prefix[j]) != char.ToLowerInvariant(dir[j]))
                    break;
                if (prefix[j] == '/')
                    matchEnd = j + 1;
            }
            if (j == len)
            {
                // The shorter of the two strings was consumed entirely without
                // a mismatch. That only makes it a valid directory-boundary
                // match if the longer string ends at exactly the same point,
                // or the very next character in the longer string is itself a
                // '/' separator. Otherwise one name is merely a character
                // prefix of the other (e.g. "db/Sub" vs "db/SubExtra") with no
                // real parent/child relationship, so the match must not be
                // force-extended past the last genuine '/' boundary above.
                if (prefix.Length == dir.Length)
                {
                    matchEnd = len;
                }
                else
                {
                    // Lengths differ here, so the longer string has a char at len.
                    string longer = prefix.Length == len ? dir : prefix;
                    if (longer[len] == '/')
                        matchEnd = len;
                }
            }
            prefix = prefix.Substring(0, matchEnd);
        }

        // Ensure prefix ends with separator
        if (prefix.Length > 0 && !prefix.EndsWith("/"))
            prefix += "/";

        return prefix;
    }

    /// <summary>
    /// Parent directory with '/' separators; "" for a bare file name, and for
    /// "" itself, where GetDirectoryName returns null.
    /// </summary>
    private static string DirOf(string path) =>
        (System.IO.Path.GetDirectoryName(path) ?? "").Replace('\\', '/');
}
