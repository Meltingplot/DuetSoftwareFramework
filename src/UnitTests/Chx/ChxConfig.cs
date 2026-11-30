using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;

namespace UnitTests.Chx;

/// <summary>
/// The configuration of the lab printer (chx350-config), pinned as the submodule config/chx350-config (K1 of design/job-path-regression-plan.md).
/// The pin is the commit that the printer image ships (meltingplot/chx350-config in rpi-image-gen, Tim 2026-11-30, D7), so the tests read the
/// macros the printer runs, not copies of them (K2). A new pin comes in a pull request of its own, which runs these tests (K3)
/// </summary>
public static class ChxConfig
{
    /// <summary>
    /// Path of the submodule relative to the repository root
    /// </summary>
    public const string SubmodulePath = "config/chx350-config";

    /// <summary>
    /// Environment variable that points the tests at another checkout of chx350-config, e.g. the one of a pull request in chx350-config (K4)
    /// </summary>
    public const string DirectoryVariable = "DSF_CHX_CONFIG";

    private static readonly Lazy<string> _directory = new(FindDirectory);

    /// <summary>
    /// Root directory of the configuration, it holds sys/, macros/ and filaments/
    /// </summary>
    public static string Directory => _directory.Value;

    /// <summary>
    /// Text files of the configuration below the given directories, as paths relative to <see cref="Directory"/> with forward slashes,
    /// in ordinal order. Binary files (with a NUL byte) are left out
    /// </summary>
    /// <param name="directories">Directories relative to <see cref="Directory"/></param>
    /// <returns>Relative paths</returns>
    public static IReadOnlyList<string> TextFiles(params string[] directories)
    {
        List<string> files = [];
        foreach (string directory in directories)
        {
            string root = Path.Combine(Directory, directory);
            if (!System.IO.Directory.Exists(root))
            {
                continue;
            }
            foreach (string file in System.IO.Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                if (!System.IO.File.ReadAllBytes(file).Contains((byte)0))
                {
                    files.Add(Path.GetRelativePath(Directory, file).Replace('\\', '/'));
                }
            }
        }
        files.Sort(StringComparer.Ordinal);
        return files;
    }

    /// <summary>
    /// Lines of a file of the configuration
    /// </summary>
    /// <param name="relativePath">Path relative to <see cref="Directory"/></param>
    /// <returns>Lines, the first one has the index 0</returns>
    public static string[] ReadLines(string relativePath) => System.IO.File.ReadAllLines(Path.Combine(Directory, relativePath));

    private static string FindDirectory()
    {
        if (Environment.GetEnvironmentVariable(DirectoryVariable) is { Length: > 0 } path)
        {
            return Path.GetFullPath(path);
        }

        for (DirectoryInfo? directory = new(TestContext.CurrentContext.TestDirectory); directory is not null; directory = directory.Parent)
        {
            if (System.IO.File.Exists(Path.Combine(directory.FullName, "src", "DuetSoftwareFramework.sln")))
            {
                string config = Path.Combine(directory.FullName, SubmodulePath);
                if (!System.IO.File.Exists(Path.Combine(config, "sys", "config.g")))
                {
                    Assert.Fail($"The pinned chx350-config is missing. Check it out with: git submodule update --init {SubmodulePath}");
                }
                return config;
            }
        }
        Assert.Fail($"Cannot find the repository root above {TestContext.CurrentContext.TestDirectory}, set {DirectoryVariable}");
        return string.Empty;
    }
}
