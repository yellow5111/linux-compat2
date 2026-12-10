using Mono.Cecil;
using Mono.Cecil.Cil;

namespace ClientPlugin.Preloading;

/// <summary>
/// Cecil rewrite of <c>Keen.VRage.Library.Filesystem.FileSystemHelpers</c> and
/// <c>Keen.VRage.Library.Filesystem.NativeFileSystem</c> in VRage.Library.dll, applied by the
/// Pulsar preloader before the assembly loads.
///
/// The engine passes paths through <c>FileSystemHelpers.ToLowerInvariantCached</c> (which
/// lowercases every path for Windows's case-insensitive filesystem) and
/// <c>FileSystemHelpers.NormalizePath</c> (whose URI-based normalisation breaks on Windows
/// backslashes on Linux), while <c>NativeFileSystem.TryOpenReadSafeHandle</c> opens a raw path
/// without passing through <c>ToLowerInvariantCached</c>. These three used to be Harmony prefixes,
/// but just like <see cref="NativeMemoryPrepatch"/> (Vikunja #1073) a runtime Harmony detour on
/// VRage.Library can be lost under tiered JIT recompilation. When that happens on Linux,
/// <c>ToLowerInvariantCached</c> reverts to lowercasing mixed-case paths such as
/// <c>Temp/.appDataTemp/SaveGames/Default SE2 Online World</c>, breaking content validation and
/// causing world saves to fail with <c>DirectoryNotFoundException</c> /
/// <c>FailureInaccessibleFiles</c>. Writing the calls directly into VRage.Library's IL leaves no
/// detour to lose.
/// </summary>
public static class PathCasePrepatch
{
    private const string HelpersTypeName = "Keen.VRage.Library.Filesystem.FileSystemHelpers";
    private const string NativeFsTypeName = "Keen.VRage.Library.Filesystem.NativeFileSystem";

    public static void Apply(AssemblyDefinition assembly)
    {
        ModuleDefinition module = assembly.MainModule;
        TypeDefinition helpers = FindType(module, HelpersTypeName);
        TypeDefinition nativeFs = FindType(module, NativeFsTypeName);

        MethodReference resolve = ImportHelper(module, nameof(LinuxPathCase.Resolve));
        MethodReference normalizeSlashes = ImportHelper(
            module,
            nameof(LinuxPathCase.NormalizeSlashes)
        );

        PatchToLowerInvariantCached(helpers, resolve);
        PatchNormalizePath(helpers, normalizeSlashes);
        PatchTryOpenReadSafeHandle(nativeFs, resolve);
    }

    private static TypeDefinition FindType(ModuleDefinition module, string fullName) =>
        module.GetType(fullName)
        ?? throw new InvalidOperationException(
            $"[LinuxCompat] {fullName} was not found in VRage.Library."
        );

    private static MethodDefinition FindMethod(TypeDefinition type, string name) =>
        type.Methods.SingleOrDefault(m => m.Name == name)
        ?? throw new InvalidOperationException(
            $"[LinuxCompat] {type.FullName}.{name} was not found in VRage.Library."
        );

    private static MethodReference ImportHelper(ModuleDefinition module, string name) =>
        module.ImportReference(
            typeof(LinuxPathCase).GetMethod(name)
                ?? throw new MissingMethodException(nameof(LinuxPathCase), name)
        );

    private static bool CallsAny(MethodDefinition method, params string[] names) =>
        method.Body.Instructions.Any(i =>
            i.OpCode.Code is Code.Call or Code.Callvirt
            && i.Operand is MethodReference callee
            && names.Contains(callee.Name)
        );

    private static void PatchToLowerInvariantCached(TypeDefinition helpers, MethodReference resolve)
    {
        MethodDefinition method = FindMethod(helpers, "ToLowerInvariantCached");
        if (
            method.HasThis
            || method.ReturnType.FullName != "System.String"
            || method.Parameters.Count != 1
            || method.Parameters[0].ParameterType.FullName != "System.String"
        )
            throw new InvalidOperationException(
                $"[LinuxCompat] {HelpersTypeName}.ToLowerInvariantCached signature changed; review the prepatch."
            );

        if (!CallsAny(method, "ToLowerInvariantNoCache", "ToLowerInvariant"))
            throw new InvalidOperationException(
                $"[LinuxCompat] {HelpersTypeName}.ToLowerInvariantCached no longer calls PathPoolManager.ToLowerInvariant; review the prepatch."
            );

        MethodBody body = method.Body;
        body.Instructions.Clear();
        body.ExceptionHandlers.Clear();
        body.Variables.Clear();
        body.InitLocals = false;
        ILProcessor il = body.GetILProcessor();
        il.Emit(OpCodes.Ldarg, method.Parameters[0]);
        il.Emit(OpCodes.Call, resolve);
        il.Emit(OpCodes.Ret);
    }

    private static void PatchNormalizePath(TypeDefinition helpers, MethodReference normalizeSlashes)
    {
        MethodDefinition method = FindMethod(helpers, "NormalizePath");
        if (
            method.HasThis
            || method.ReturnType.FullName != "System.String"
            || method.Parameters.Count != 1
            || method.Parameters[0].ParameterType.FullName != "System.String"
        )
            throw new InvalidOperationException(
                $"[LinuxCompat] {HelpersTypeName}.NormalizePath signature changed; review the prepatch."
            );

        if (!CallsAny(method, "NormalizeNoCache", "Normalize"))
            throw new InvalidOperationException(
                $"[LinuxCompat] {HelpersTypeName}.NormalizePath no longer calls PathPoolManager.Normalize; review the prepatch."
            );

        PrependParameterRewrite(method, method.Parameters[0], normalizeSlashes);
    }

    private static void PatchTryOpenReadSafeHandle(TypeDefinition nativeFs, MethodReference resolve)
    {
        MethodDefinition method = FindMethod(nativeFs, "TryOpenReadSafeHandle");
        if (
            !method.HasThis
            || method.ReturnType.FullName != "System.Boolean"
            || method.Parameters.Count < 1
            || method.Parameters[0].ParameterType.FullName != "System.String"
        )
            throw new InvalidOperationException(
                $"[LinuxCompat] {NativeFsTypeName}.TryOpenReadSafeHandle signature changed; review the prepatch."
            );

        if (!CallsAny(method, "OpenHandle"))
            throw new InvalidOperationException(
                $"[LinuxCompat] {NativeFsTypeName}.TryOpenReadSafeHandle no longer calls File.OpenHandle; review the prepatch."
            );

        PrependParameterRewrite(method, method.Parameters[0], resolve);
    }

    private static void PrependParameterRewrite(
        MethodDefinition method,
        ParameterDefinition parameter,
        MethodReference helper
    )
    {
        MethodBody body = method.Body;
        if (body.Instructions.Count == 0)
            throw new InvalidOperationException(
                $"[LinuxCompat] {method.FullName} has an empty body; review the prepatch."
            );

        Instruction first = body.Instructions[0];
        ILProcessor il = body.GetILProcessor();
        il.InsertBefore(first, il.Create(OpCodes.Ldarg, parameter));
        il.InsertBefore(first, il.Create(OpCodes.Call, helper));
        il.InsertBefore(first, il.Create(OpCodes.Starg, parameter));
        if (body.MaxStackSize < 1)
            body.MaxStackSize = 1;
    }
}

/// <summary>
/// The Linux path-handling implementation <see cref="PathCasePrepatch"/> writes into
/// VRage.Library. VRage.Library calls these methods directly, so their signatures must not name
/// game types: resolving one would load the unpatched game assembly.
/// </summary>
public static class LinuxPathCase
{
    public static string NormalizeSlashes(string path) =>
        string.IsNullOrEmpty(path) ? path : path.Replace('\\', Path.DirectorySeparatorChar);

    public static string Resolve(string path)
    {
        if (string.IsNullOrEmpty(path))
            return path;

        string normalized = path.Replace('\\', Path.DirectorySeparatorChar);
        if (File.Exists(normalized) || Directory.Exists(normalized))
            return normalized;

        string basePath = Environment.CurrentDirectory;
        bool rooted = Path.IsPathRooted(normalized);
        string absolute = Path.GetFullPath(normalized, basePath);
        string root = Path.GetPathRoot(absolute)!;
        string current = root;
        string[] segments = absolute[root.Length..]
            .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < segments.Length; i++)
        {
            string? exact = null;
            string? insensitive = null;
            bool ambiguous = false;
            try
            {
                foreach (string entry in Directory.EnumerateFileSystemEntries(current))
                {
                    string name = Path.GetFileName(entry);
                    if (string.Equals(name, segments[i], StringComparison.Ordinal))
                    {
                        exact = entry;
                        break;
                    }
                    if (!string.Equals(name, segments[i], StringComparison.OrdinalIgnoreCase))
                        continue;
                    ambiguous = insensitive != null;
                    insensitive ??= entry;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }

            string? match = exact ?? (ambiguous ? null : insensitive);
            if (match == null)
            {
                for (; i < segments.Length; i++)
                    current = Path.Combine(current, segments[i]);
                break;
            }
            current = match;
        }
        return rooted ? current : Path.GetRelativePath(basePath, current);
    }
}
