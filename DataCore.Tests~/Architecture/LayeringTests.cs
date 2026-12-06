using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Xunit;

namespace DataCore.Tests.Architecture;

/// <summary>
/// Enforces the dependency rules of the target architecture (CHECKLIST 0-01, 0-03, 17.1-02,
/// 17.3-02, 21-02): Core depends on nothing but the base library, and avoids APIs that break
/// under IL2CPP or on platforms without threads, sockets or a file system.
/// </summary>
public class LayeringTests
{
    private static readonly Assembly Core = typeof(AroAro.DataCore.IDataSet).Assembly;
    private static readonly Assembly LiteDbProvider = typeof(AroAro.DataCore.LiteDb.LiteDbDataStore).Assembly;
    private static readonly Assembly Composition = typeof(AroAro.DataCore.DataCoreStore).Assembly;

    private static readonly string[] BaseLibrary = { "netstandard", "mscorlib", "System", "System.Runtime", "System.Core" };

    [Fact]
    public void Core_References_Only_The_Base_Library()
    {
        var extra = Core.GetReferencedAssemblies().Select(a => a.Name)
            .Where(n => !BaseLibrary.Contains(n)).ToList();
        Assert.True(extra.Count == 0, "Core references: " + string.Join(", ", extra));
    }

    [Fact]
    public void LiteDb_Provider_Does_Not_Reference_Unity_Or_DataFrame()
    {
        var names = LiteDbProvider.GetReferencedAssemblies().Select(a => a.Name).ToList();
        Assert.DoesNotContain(names, n => n.StartsWith("UnityEngine", StringComparison.Ordinal));
        Assert.DoesNotContain("Microsoft.Data.Analysis", names);
        Assert.DoesNotContain("AroAro.DataCore.Runtime", names);
    }

    [Fact]
    public void Composition_Does_Not_Reference_Unity()
    {
        var names = Composition.GetReferencedAssemblies().Select(a => a.Name).ToList();
        Assert.DoesNotContain(names, n => n.StartsWith("UnityEngine", StringComparison.Ordinal));
    }

    /// <summary>Source patterns Core must not use, and why.</summary>
    private static readonly (string Pattern, string Why)[] BannedInCore =
    {
        (@"\bTask\.Run\s*\(", "no thread pool on WebGL; use DataCoreScheduler"),
        (@"\bnew\s+Thread\s*\(|\bThreadPool\.", "no threads on WebGL; use DataCoreScheduler"),
        (@"\bSystem\.Net\b|\bSocket\b|\bHttpClient\b", "networking belongs to transports/connectors"),
        (@"\bFile\.\w+\s*\(|\bDirectory\.\w+\s*\(|\bFileStream\b", "file access belongs to the platform layer"),
        (@"\bdynamic\b", "not supported by IL2CPP"),
        (@"Reflection\.Emit|\.Compile\s*\(\s*\)|\bActivator\.CreateInstance\b|\bMakeGenericType\b", "runtime code generation is not AOT-safe"),
        (@"\bUnityEngine\b|\bLiteDB\b|Microsoft\.Data\.Analysis", "Core is engine- and storage-independent"),
    };

    /// <summary>Files allowed to use a banned API because they are the sanctioned wrapper for it.</summary>
    private static readonly Dictionary<string, string> Allowed = new()
    {
        ["DataCoreScheduler.cs"] = @"\bTask\.Run\s*\(",
    };

    [Fact]
    public void Core_Source_Avoids_Platform_Sensitive_Apis()
    {
        var violations = new List<string>();
        foreach (var file in Directory.GetFiles(CoreSourceDir(), "*.cs", SearchOption.AllDirectories))
        {
            var lines = File.ReadAllLines(file);
            for (int i = 0; i < lines.Length; i++)
            {
                var code = StripComment(lines[i]);
                foreach (var (pattern, why) in BannedInCore)
                {
                    if (Allowed.TryGetValue(Path.GetFileName(file), out var ok) && ok == pattern) continue;
                    if (Regex.IsMatch(code, pattern))
                        violations.Add($"{Path.GetFileName(file)}:{i + 1}: {why}: {lines[i].Trim()}");
                }
            }
        }
        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    /// <summary>Removes string literals and comments so only code is matched.</summary>
    private static string StripComment(string line)
    {
        var trimmed = line.TrimStart();
        if (trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith("*", StringComparison.Ordinal)) return "";
        var code = Regex.Replace(line, @"\$?@?""(?:[^""\\]|\\.)*""", "\"\"");
        int idx = code.IndexOf("//", StringComparison.Ordinal);
        return idx >= 0 ? code.Substring(0, idx) : code;
    }

    private static string CoreSourceDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "Runtime", "Core")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(dir.FullName, "Runtime", "Core");
    }
}
