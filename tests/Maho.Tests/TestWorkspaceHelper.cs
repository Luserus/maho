using System;
using System.IO;

namespace Maho.Tests;

internal static class TestWorkspaceHelper
{
    public static string GetWorkspaceRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "tests", "Maho.Tests", "TestWorkspace");
            if (Directory.Exists(candidate))
                return candidate;

            string localCandidate = Path.Combine(dir.FullName, "TestWorkspace");
            if (Directory.Exists(localCandidate))
                return localCandidate;

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate 'tests/Maho.Tests/TestWorkspace'.");
    }

    public static string GetFile(params string[] relativeParts)
    {
        string path = Path.Combine([GetWorkspaceRoot(), .. relativeParts]);
        if (!File.Exists(path))
            throw new FileNotFoundException("Could not locate test workspace file.", path);
        return path;
    }
}

