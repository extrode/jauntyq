using System.Collections.Generic;

namespace Extrode.JauntyQ.Analysis.Migrations;

/// <summary>
/// Migrations are ordered and tracked by bare file name, so two files with the
/// same name in different subdirectories are ambiguous. Shared by the
/// generator (JNT9005) and <c>jauntyq migrate status</c> so both refuse the
/// same layouts.
/// </summary>
public static class MigrationFileNames
{
    /// <summary>
    /// Each bare file name used by more than one path, with the first path seen
    /// and the later one, in input order. One entry per repeat.
    /// </summary>
    public static List<(string Name, string FirstPath, string SecondPath)> FindDuplicates(IEnumerable<string> paths)
    {
        var duplicates = new List<(string Name, string FirstPath, string SecondPath)>();
        var firstPathByName = new Dictionary<string, string>(System.StringComparer.Ordinal);
        foreach (var path in paths)
        {
            string name = System.IO.Path.GetFileName(path);
            if (firstPathByName.TryGetValue(name, out var first))
                duplicates.Add((name, first, path));
            else
                firstPathByName[name] = path;
        }
        return duplicates;
    }
}
