using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using Xunit;

namespace DataCore.Tests.Architecture;

/// <summary>
/// Enforces the dependency rules of the target architecture (CHECKLIST 0-01, 0-03, 17.1-02,
/// 17.3-02, 21-02).
/// </summary>
/// <remarks>
/// Two sources of truth are checked: the asmdef files Unity compiles from, and the IL of the
/// compiled assemblies. IL is what actually runs, so it cannot be hidden by comments, strings,
/// <c>using static</c> or formatting the way a source scan can.
/// </remarks>
public class LayeringTests
{
    private static readonly Assembly Core = typeof(AroAro.DataCore.IDataSet).Assembly;
    private static readonly Assembly LiteDbProvider = typeof(AroAro.DataCore.LiteDb.LiteDbDataStore).Assembly;
    private static readonly Assembly Composition = typeof(AroAro.DataCore.DataCoreStore).Assembly;

    private static readonly string[] BaseLibrary = { "netstandard", "mscorlib", "System", "System.Runtime", "System.Core" };

    // ── asmdef: what Unity compiles ────────────────────────────────

    [Fact]
    public void Core_Asmdef_Has_No_References_And_No_Engine()
    {
        var a = ReadAsmdef("Core", "AroAro.DataCore.Core.asmdef");
        Assert.Empty(Strings(a, "references"));
        Assert.Empty(Strings(a, "precompiledReferences"));
        Assert.True(a.GetProperty("overrideReferences").GetBoolean(), "Core must override references so no plugin DLL is auto-referenced.");
        Assert.True(a.GetProperty("noEngineReferences").GetBoolean(), "Core must not reference UnityEngine.");
    }

    [Fact]
    public void LiteDb_Asmdef_References_Only_Core_And_LiteDB()
    {
        var a = ReadAsmdef("LiteDb", "AroAro.DataCore.LiteDb.asmdef");
        Assert.Equal(new[] { "AroAro.DataCore.Core" }, Strings(a, "references"));
        Assert.Equal(new[] { "LiteDB.dll" }, Strings(a, "precompiledReferences"));
        Assert.True(a.GetProperty("overrideReferences").GetBoolean());
        Assert.True(a.GetProperty("noEngineReferences").GetBoolean());
    }

    [Fact]
    public void Runtime_Asmdef_Has_No_Engine_And_No_Unity_Assemblies()
    {
        var a = ReadAsmdef("Composition", "AroAro.DataCore.Runtime.asmdef");
        Assert.All(Strings(a, "references"), r => Assert.Contains(r, new[] { "AroAro.DataCore.Core", "AroAro.DataCore.LiteDb" }));
        Assert.True(a.GetProperty("noEngineReferences").GetBoolean());
    }

    [Theory]
    [InlineData("AroAro.DataCore.Core.csproj", "Core")]
    [InlineData("AroAro.DataCore.LiteDb.csproj", "LiteDb")]
    [InlineData("AroAro.DataCore.Runtime.csproj", "Composition")]
    public void Headless_Projects_Compile_Exactly_The_Asmdef_Folder(string project, string folder)
    {
        var text = File.ReadAllText(Path.Combine(RepoRoot(), "Build~", project));
        Assert.Contains($"<Compile Include=\"../Runtime/{folder}/**/*.cs\" />", text);
        Assert.Equal(1, text.Split("<Compile ").Length - 1);
    }

    [Fact]
    public void Every_Package_Asset_Has_A_Meta_File()
    {
        // A git-installed package is immutable: an asset without a .meta is ignored by Unity.
        var root = RepoRoot();
        var missing = new[] { "Runtime", "Editor", "Tests" }
            .SelectMany(d => Directory.EnumerateFileSystemEntries(Path.Combine(root, d), "*", SearchOption.AllDirectories))
            .Where(p => !p.EndsWith(".meta", StringComparison.Ordinal) && !File.Exists(p + ".meta"))
            .Select(p => Path.GetRelativePath(root, p))
            .ToList();
        Assert.True(missing.Count == 0, "Missing .meta: " + string.Join(", ", missing));
    }

    // ── IL: what actually runs ─────────────────────────────────────

    [Fact]
    public void Core_References_Only_The_Base_Library()
    {
        var extra = Core.GetReferencedAssemblies().Select(a => a.Name).Where(n => !BaseLibrary.Contains(n)).ToList();
        Assert.True(extra.Count == 0, "Core references: " + string.Join(", ", extra));
    }

    [Fact]
    public void Providers_Do_Not_Reference_Unity()
    {
        foreach (var asm in new[] { LiteDbProvider, Composition })
        {
            var names = asm.GetReferencedAssemblies().Select(a => a.Name).ToList();
            Assert.DoesNotContain(names, n => n.StartsWith("UnityEngine", StringComparison.Ordinal));
        }
        Assert.DoesNotContain("Microsoft.Data.Analysis", LiteDbProvider.GetReferencedAssemblies().Select(a => a.Name));
        Assert.DoesNotContain("AroAro.DataCore.Runtime", LiteDbProvider.GetReferencedAssemblies().Select(a => a.Name));
    }

    /// <summary>(declaring type, member or "*", reason). A type ending in ".*" bans a namespace.</summary>
    private static readonly (string Type, string Member, string Why)[] Threading =
    {
        ("System.Threading.Tasks.Task", "Run", "no thread pool on WebGL; use DataCoreScheduler"),
        ("System.Threading.Tasks.Task", ".ctor", "use DataCoreScheduler"),
        ("System.Threading.Tasks.TaskFactory", "StartNew", "use DataCoreScheduler"),
        ("System.Threading.Tasks.Parallel", "*", "no threads on WebGL"),
        ("System.Threading.Thread", ".ctor", "no threads on WebGL"),
        ("System.Threading.ThreadPool", "*", "no threads on WebGL"),
        ("System.Threading.Timer", "*", "no threads on WebGL"),
    };

    private static readonly (string Type, string Member, string Why)[] PlatformAndAot =
    {
        ("System.IO.File", "*", "file access belongs to the platform layer"),
        ("System.IO.Directory", "*", "file access belongs to the platform layer"),
        ("System.IO.FileStream", "*", "file access belongs to the platform layer"),
        ("System.IO.FileInfo", "*", "file access belongs to the platform layer"),
        ("System.IO.DirectoryInfo", "*", "file access belongs to the platform layer"),
        ("System.Net.*", "*", "networking belongs to transports and connectors"),
        ("System.Reflection.Emit.*", "*", "runtime code generation is not AOT-safe"),
        ("System.Linq.Expressions.LambdaExpression", "Compile", "runtime code generation is not AOT-safe"),
        ("System.Linq.Expressions.Expression`1", "Compile", "runtime code generation is not AOT-safe"),
        ("System.Activator", "CreateInstance", "reflection-based construction is not AOT-safe"),
        ("System.Type", "MakeGenericType", "not AOT-safe"),
        ("System.Type", "GetType", "type lookup by name is stripped by IL2CPP"),
        ("System.Type", "GetMethod", "reflection is stripped by IL2CPP"),
        ("System.Type", "GetMethods", "reflection is stripped by IL2CPP"),
        ("System.Type", "GetProperty", "reflection is stripped by IL2CPP"),
        ("System.Type", "GetProperties", "reflection is stripped by IL2CPP"),
        ("System.Type", "GetField", "reflection is stripped by IL2CPP"),
        ("System.Type", "GetFields", "reflection is stripped by IL2CPP"),
        ("System.Type", "InvokeMember", "reflection is stripped by IL2CPP"),
        ("System.Reflection.MethodInfo", "MakeGenericMethod", "not AOT-safe"),
        ("System.Reflection.MethodBase", "Invoke", "reflection is stripped by IL2CPP"),
        ("System.Reflection.Assembly", "*", "assembly loading is not available on IL2CPP/WebGL"),
        ("Microsoft.CSharp.RuntimeBinder.*", "*", "dynamic is not supported by IL2CPP"),
    };

    /// <summary>The sanctioned wrapper for each banned call.</summary>
    private static readonly (string CallerType, string BannedType, string BannedMember)[] Allowed =
    {
        ("AroAro.DataCore.Platform.DataCoreScheduler", "System.Threading.Tasks.Task", "Run"),
        ("AroAro.DataCore.Platform.DataCoreScheduler", "System.Threading.Timer", "*"),
    };

    [Fact]
    public void Core_IL_Avoids_Platform_Sensitive_Apis()
        => AssertNoBannedCalls(Core, Threading.Concat(PlatformAndAot).ToArray());

    [Fact]
    public void Provider_And_Composition_IL_Avoid_Raw_Threads()
    {
        AssertNoBannedCalls(LiteDbProvider, Threading);
        AssertNoBannedCalls(Composition, Threading);
    }

    [Fact]
    public void Scanner_Detects_A_Known_Violation()
    {
        // Guards the guard: this test assembly calls Task.Run, so a working scanner must see it.
        var hits = BannedCalls(typeof(LayeringTests).Assembly, Threading);
        Assert.Contains(hits, h => h.Contains("Task::Run"));
        _ = System.Threading.Tasks.Task.Run(() => { });
    }

    private static void AssertNoBannedCalls(Assembly assembly, (string, string, string)[] rules)
    {
        var hits = BannedCalls(assembly, rules);
        Assert.True(hits.Count == 0, assembly.GetName().Name + ":" + Environment.NewLine + string.Join(Environment.NewLine, hits));
    }

    private static List<string> BannedCalls(Assembly assembly, (string Type, string Member, string Why)[] rules)
    {
        var hits = new List<string>();
        using var stream = File.OpenRead(assembly.Location);
        using var pe = new PEReader(stream);
        var md = pe.GetMetadataReader();

        foreach (var typeHandle in md.TypeDefinitions)
        {
            var type = md.GetTypeDefinition(typeHandle);
            string caller = FullName(md, typeHandle);
            string outer = OutermostName(md, type, caller);
            foreach (var methodHandle in type.GetMethods())
            {
                var method = md.GetMethodDefinition(methodHandle);
                if (method.RelativeVirtualAddress == 0) continue;
                var il = pe.GetMethodBody(method.RelativeVirtualAddress).GetILBytes();
                foreach (var token in Tokens(il))
                {
                    if (!TryDescribe(md, token, out var targetType, out var member)) continue;
                    foreach (var (bannedType, bannedMember, why) in rules)
                    {
                        bool typeMatch = bannedType.EndsWith(".*", StringComparison.Ordinal)
                            ? targetType.StartsWith(bannedType.Substring(0, bannedType.Length - 1), StringComparison.Ordinal)
                            : targetType == bannedType;
                        if (!typeMatch || (bannedMember != "*" && bannedMember != member)) continue;
                        if (Allowed.Any(a => (a.CallerType == caller || a.CallerType == outer) && a.BannedType == bannedType && a.BannedMember == bannedMember)) continue;
                        hits.Add($"{caller}::{md.GetString(method.Name)} → {targetType}::{member} ({why})");
                    }
                }
            }
        }
        return hits.Distinct().ToList();
    }

    /// <summary>Compiler-generated closures and state machines are nested in the type that wrote the code.</summary>
    private static string OutermostName(MetadataReader md, TypeDefinition type, string fallback)
    {
        var current = type;
        var handle = default(TypeDefinitionHandle);
        while (!current.GetDeclaringType().IsNil)
        {
            handle = current.GetDeclaringType();
            current = md.GetTypeDefinition(handle);
        }
        return handle.IsNil ? fallback : FullName(md, handle);
    }

    private static readonly Dictionary<short, OperandType> OperandTypes = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(f => (OpCode)f.GetValue(null))
        .ToDictionary(o => o.Value, o => o.OperandType);

    /// <summary>Metadata tokens referenced by member-bearing instructions.</summary>
    private static IEnumerable<int> Tokens(byte[] il)
    {
        int i = 0;
        while (i < il.Length)
        {
            short code = il[i] == 0xFE ? (short)(0xFE00 | il[i + 1]) : il[i];
            i += il[i] == 0xFE ? 2 : 1;
            var operand = OperandTypes.TryGetValue(code, out var t) ? t : OperandType.InlineNone;
            switch (operand)
            {
                case OperandType.InlineMethod:
                case OperandType.InlineField:
                case OperandType.InlineTok:
                case OperandType.InlineType:
                    yield return BitConverter.ToInt32(il, i);
                    i += 4; break;
                case OperandType.InlineNone: break;
                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar: i += 1; break;
                case OperandType.InlineVar: i += 2; break;
                case OperandType.InlineI8:
                case OperandType.InlineR: i += 8; break;
                case OperandType.InlineSwitch:
                    int n = BitConverter.ToInt32(il, i);
                    i += 4 + 4 * n; break;
                default: i += 4; break; // InlineBrTarget, InlineI, InlineSig, InlineString, ShortInlineR
            }
        }
    }

    private static bool TryDescribe(MetadataReader md, int token, out string type, out string member)
    {
        type = member = null;
        var handle = MetadataTokens.EntityHandle(token);
        switch (handle.Kind)
        {
            case HandleKind.MemberReference:
                var mr = md.GetMemberReference((MemberReferenceHandle)handle);
                member = md.GetString(mr.Name);
                type = ParentName(md, mr.Parent);
                return type != null;
            case HandleKind.MethodSpecification:
                var ms = md.GetMethodSpecification((MethodSpecificationHandle)handle);
                return TryDescribe(md, MetadataTokens.GetToken(ms.Method), out type, out member);
            case HandleKind.TypeReference:
                type = FullName(md, (TypeReferenceHandle)handle);
                member = "*type*";
                return true;
            default:
                return false;
        }
    }

    private static string ParentName(MetadataReader md, EntityHandle parent)
    {
        switch (parent.Kind)
        {
            case HandleKind.TypeReference: return FullName(md, (TypeReferenceHandle)parent);
            case HandleKind.TypeDefinition: return FullName(md, (TypeDefinitionHandle)parent);
            case HandleKind.TypeSpecification:
                // Generic instantiation: read the generic type definition from the signature blob.
                var spec = md.GetTypeSpecification((TypeSpecificationHandle)parent);
                var reader = md.GetBlobReader(spec.Signature);
                if (reader.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance) return null;
                reader.ReadSignatureTypeCode();
                var inner = reader.ReadTypeHandle();
                return inner.Kind == HandleKind.TypeReference ? FullName(md, (TypeReferenceHandle)inner)
                     : inner.Kind == HandleKind.TypeDefinition ? FullName(md, (TypeDefinitionHandle)inner) : null;
            default: return null;
        }
    }

    private static string FullName(MetadataReader md, TypeReferenceHandle h)
    {
        var t = md.GetTypeReference(h);
        if (t.ResolutionScope.Kind == HandleKind.TypeReference)
            return FullName(md, (TypeReferenceHandle)t.ResolutionScope) + "+" + md.GetString(t.Name);
        var ns = md.GetString(t.Namespace);
        return ns.Length == 0 ? md.GetString(t.Name) : ns + "." + md.GetString(t.Name);
    }

    private static string FullName(MetadataReader md, TypeDefinitionHandle h)
    {
        var t = md.GetTypeDefinition(h);
        if (!t.GetDeclaringType().IsNil) return FullName(md, t.GetDeclaringType()) + "+" + md.GetString(t.Name);
        var ns = md.GetString(t.Namespace);
        return ns.Length == 0 ? md.GetString(t.Name) : ns + "." + md.GetString(t.Name);
    }

    // ── helpers ────────────────────────────────────────────────────

    private static JsonElement ReadAsmdef(string folder, string file)
        => JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "Runtime", folder, file))).RootElement;

    private static string[] Strings(JsonElement e, string property)
        => e.TryGetProperty(property, out var p) ? p.EnumerateArray().Select(x => x.GetString()).ToArray() : Array.Empty<string>();

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "package.json"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return dir.FullName;
    }
}
