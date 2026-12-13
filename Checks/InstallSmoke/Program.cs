// Parts of this file were contributed by derrickmehaffy (PRs #26, #27, #28) under the MIT License:
//
// MIT License
//
// Copyright (c) 2026 SpaceGT
// Copyright (c) 2026 Viktor Ferenczi
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all
// copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
// SOFTWARE.

using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using ClientPlugin.Preloading;
using HarmonyLib;

// Standalone check: installs every LinuxCompat Harmony patch against the original game
// binaries without starting the game. All transpilers execute during installation, so this
// validates every IL anchor. Run with the Game2 directory as the first argument (defaults
// to the standard Steam location) and SE2_NATIVE_DIR pointing at the native libraries.

const string withoutFsrOption = "--without-fsr";
string game2 =
    args.FirstOrDefault(arg => arg != withoutFsrOption)
    ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".steam",
        "debian-installation",
        "steamapps",
        "common",
        "SpaceEngineers2",
        "Game2"
    );
if (!Directory.Exists(game2))
{
    Console.Error.WriteLine($"Game2 directory not found: {game2}");
    return 1;
}

// Pulsar's Steamworks wrapper takes precedence over the game copy, then the game directory,
// mirroring the resolver order in Pulsar's Modern launcher.
string pulsarLibraries =
    Environment.GetEnvironmentVariable("PULSAR_LIBRARIES")
    ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Pulsar",
        "Libraries",
        "Modern"
    );
AppDomain.CurrentDomain.AssemblyResolve += (_, resolveArgs) =>
{
    string name = new AssemblyName(resolveArgs.Name).Name!;
    foreach (string directory in new[] { pulsarLibraries, game2 })
    {
        string path = Path.Combine(directory, name + ".dll");
        if (File.Exists(path))
            return Assembly.LoadFrom(path);
    }
    return null;
};

try
{
    Assembly library = CheckLibraryPrepatch(game2);
    CheckSteamPrepatch(game2);
    Preloader.Initialize();
    Preloader.Finish();
    int patchedMethods = Harmony.GetAllPatchedMethods().Count();
    if (patchedMethods != 81)
        throw new InvalidOperationException(
            $"Expected 81 patched methods, found {patchedMethods}."
        );
    CheckNoPathCaseHarmonyPatches(library);
    CheckTimestampPatches();
    CheckUpsampling(expectFsr: !args.Contains(withoutFsrOption));
    Console.WriteLine($"OK: {patchedMethods} LinuxCompat methods patched against {game2}");
    return 0;
}
catch (Exception exception)
{
    Console.Error.WriteLine("FAILED: " + exception);
    return 2;
}
finally
{
    // CheckLibraryPrepatch writes the patched VRage.Library.dll here; leave nothing behind.
    try
    {
        Directory.Delete(
            Path.Combine(
                Path.GetTempPath(),
                $"LinuxCompat-LibraryPrepatch-{Environment.ProcessId}"
            ),
            recursive: true
        );
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
}

static void CheckUpsampling(bool expectFsr)
{
    if (!expectFsr)
        Environment.SetEnvironmentVariable("SE2_FIDELITYFX_LIBRARY", "/dev/null");

    Type manager = Type.GetType(
        "Keen.VRage.Render12.Core.Systems.SettingsManager, VRage.Render12",
        true
    )!;
    // The constructor needs a GPU device. The getters only read settings structs.
    object instance = RuntimeHelpers.GetUninitializedObject(manager);
    FieldInfo drs = AccessTools.Field(manager, "_drs");
    FieldInfo preferFsr4 = AccessTools.Field(drs.FieldType, "PreferFSR4");
    FieldInfo mode = AccessTools.Field(drs.FieldType, "AAMode");
    object settings = drs.GetValue(instance)!;
    preferFsr4.SetValue(settings, true);
    mode.SetValue(settings, Enum.Parse(mode.FieldType, "FSR"));
    drs.SetValue(instance, settings);

    object result = AccessTools.PropertyGetter(manager, "DRS").Invoke(instance, null)!;
    string expected = expectFsr ? "FSR" : "FXAA";
    if ((bool)preferFsr4.GetValue(result)! || mode.GetValue(result)!.ToString() != expected)
        throw new InvalidOperationException($"Expected {expected} with PreferFSR4 disabled.");
    if (!settings.Equals(drs.GetValue(instance)))
        throw new InvalidOperationException("The upsampling patch changed the stored settings.");
    foreach (
        string flag in new[] { "IsFSREnabledAndAllowed", "IsTemporalUpscalingEnabledAndAllowed" }
    )
    {
        bool enabled = (bool)AccessTools.PropertyGetter(manager, flag).Invoke(instance, null)!;
        if (enabled != expectFsr)
            throw new InvalidOperationException($"{flag} disagrees with {expected}.");
    }
    Console.WriteLine($"OK: {expected} with matching render flags and unchanged stored settings");
}

// The floating object spawn time must not overflow at uptimes past the vanilla limit (about
// 10.7 days on Linux), and the continuation queue clock must follow the real one even though
// this machine has been up long enough for the vanilla formula to wrap around.
static void CheckTimestampPatches()
{
    const BindingFlags all =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    Assembly plugin = typeof(Preloader).Assembly;

    MethodInfo spawnTime = plugin
        .GetType("ClientPlugin.Patches.SystemAbstraction.FloatingObjectTrashRemovalPatch", true)!
        .GetMethod("SpawnTime", all)!;
    long thirtyDays = 30L * 86400 * Stopwatch.Frequency;
    var spawned = (TimeSpan)spawnTime.Invoke(null, [thirtyDays, 0L])!;
    if (Math.Abs((spawned - TimeSpan.FromDays(30)).Ticks) > 1)
        throw new InvalidOperationException($"SpawnTime(30 days) returned {spawned}.");
    if ((TimeSpan)spawnTime.Invoke(null, [thirtyDays + Stopwatch.Frequency, 0L])! <= spawned)
        throw new InvalidOperationException("SpawnTime is not increasing.");
    bool vanillaThrows = false;
    try
    {
        TimeSpan.FromMilliseconds(thirtyDays, 0L);
    }
    catch (ArgumentOutOfRangeException)
    {
        vanillaThrows = true;
    }
    Console.WriteLine(
        $"OK: SpawnTime at 30 days of uptime is {spawned} (vanilla throws: {vanillaThrows})"
    );

    Type component = Type.GetType(
        "Keen.Game2.Simulation.GameSystems.TrashRemoval.FloatingObjectTrashRemovalSessionComponent, Game2.Simulation",
        true
    )!;
    MethodInfo added = component
        .GetMethods(all)
        .Single(method => method.Name.Contains("g__OnFloatingObjectAdded|"));
    List<CodeInstruction> patched = PatchProcessor.GetCurrentInstructions(added);
    if (
        !patched.Any(instruction => Equals(instruction.operand, spawnTime))
        || patched.Any(instruction =>
            instruction.operand is MethodInfo { Name: nameof(TimeSpan.FromMilliseconds) }
        )
    )
        throw new InvalidOperationException("OnFloatingObjectAdded does not call SpawnTime.");
    Console.WriteLine("OK: OnFloatingObjectAdded calls SpawnTime");

    Type queueType = Type.GetType(
        "Keen.VRage.Library.Threading.ContinuationQueue, VRage.Library",
        true
    )!;
    var queue = (IDisposable)Activator.CreateInstance(queueType, ["InstallSmoke", null])!;
    using (queue)
    {
        long ticks = (long)queueType.GetProperty("Ticks", all)!.GetValue(queue)!;
        long expected = Stopwatch.GetElapsedTime(0).Ticks;
        long vanilla = Stopwatch.GetTimestamp() * 10000000 / Stopwatch.Frequency;
        if (Math.Abs(ticks - expected) > TimeSpan.TicksPerSecond)
            throw new InvalidOperationException(
                $"ContinuationQueue.Ticks is {ticks}, expected about {expected}."
            );
        Console.WriteLine(
            $"OK: ContinuationQueue.Ticks is {TimeSpan.FromTicks(ticks)} (vanilla formula: {TimeSpan.FromTicks(vanilla)})"
        );
    }
}

// Applies the Cecil rewrite the Pulsar preloader performs, loads the result, and force-JITs
// the two rewritten methods so bad IL or unresolvable Steamworks members fail here instead
// of mid-startup.
static void CheckSteamPrepatch(string game2)
{
    string patched = Path.Combine(
        Path.GetTempPath(),
        $"LinuxCompat-SteamPrepatch-{Environment.ProcessId}"
    );
    Directory.CreateDirectory(patched);
    string output = Path.Combine(patched, "VRage.Steam.dll");

    var resolver = new Mono.Cecil.DefaultAssemblyResolver();
    resolver.AddSearchDirectory(game2);
    using (
        var assembly = Mono.Cecil.AssemblyDefinition.ReadAssembly(
            Path.Combine(game2, "VRage.Steam.dll"),
            new Mono.Cecil.ReaderParameters { AssemblyResolver = resolver }
        )
    )
    {
        // Always with the opt-in rewrite on: the check exists to validate every IL anchor, and
        // an anchor that is only exercised when an environment variable is set is exactly the
        // one that rots unnoticed.
        SteamPrepatch.Apply(assembly, disableForcedRedownload: true);
        // Pulsar clears the R2R native code when writing preloader-patched assemblies.
        assembly.MainModule.Attributes |= Mono.Cecil.ModuleAttributes.ILOnly;
        assembly.Write(output);
    }

    Assembly steam = Assembly.LoadFrom(output);
    foreach (
        (string typeName, string methodName) in new[]
        {
            ("Keen.VRage.Steam.UGC.SteamUGCServiceComponent", "RefreshSubscribedItemSet"),
            ("Keen.VRage.Steam.EngineComponents.SteamGameServiceComponent", "InitializeAsUser"),
        }
    )
    {
        MethodInfo method =
            steam
                .GetType(typeName, throwOnError: true)!
                .GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(typeName, methodName);
        System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(method.MethodHandle);
        Console.WriteLine($"OK: prepared {typeName}.{methodName}");
    }

    // The forced-redownload rewrite lands in a compiler-generated async state machine, which is
    // named rather than declared, so it is looked up the same way the patch does.
    Type component = steam.GetType(
        "Keen.VRage.Steam.UGC.SteamUGCServiceComponent",
        throwOnError: true
    )!;
    Type downloadItem =
        component
            .GetNestedTypes(BindingFlags.NonPublic)
            .SingleOrDefault(nested =>
                nested.Name.StartsWith("<DownloadItem>d__", StringComparison.Ordinal)
            )
        ?? throw new InvalidOperationException("DownloadItem state machine not found.");
    MethodInfo moveNext =
        downloadItem.GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingMethodException(downloadItem.Name, "MoveNext");
    System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(moveNext.MethodHandle);
    Console.WriteLine($"OK: prepared {component.FullName}.{downloadItem.Name}.MoveNext");
}

// Applies the VRage.Library Cecil rewrites the preloader performs, loads the rewritten assembly
// before Harmony runs, force-JITs every rewritten method, and exercises the path-case methods
// against a real mixed-case directory on disk.
static Assembly CheckLibraryPrepatch(string game2)
{
    const BindingFlags any =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

    string patched = Path.Combine(
        Path.GetTempPath(),
        $"LinuxCompat-LibraryPrepatch-{Environment.ProcessId}"
    );
    Directory.CreateDirectory(patched);
    string output = Path.Combine(patched, "VRage.Library.dll");

    var resolver = new Mono.Cecil.DefaultAssemblyResolver();
    resolver.AddSearchDirectory(game2);
    using (
        var assembly = Mono.Cecil.AssemblyDefinition.ReadAssembly(
            Path.Combine(game2, "VRage.Library.dll"),
            new Mono.Cecil.ReaderParameters { AssemblyResolver = resolver }
        )
    )
    {
        NativeMemoryPrepatch.Apply(assembly);
        PathCasePrepatch.Apply(assembly);
        assembly.MainModule.Attributes |= Mono.Cecil.ModuleAttributes.ILOnly;
        assembly.Write(output);
    }

    Assembly library = Assembly.LoadFrom(output);
    foreach (
        (string typeName, string methodName) in new[]
        {
            ("Keen.VRage.Library.Memory.NativeMemory", "get_TotalAllocated"),
            ("Keen.VRage.Library.Memory.NativeMemory", "Allocate"),
            ("Keen.VRage.Library.Memory.NativeMemory", "GetAllocationSize"),
            ("Keen.VRage.Library.Memory.NativeMemory", "Free"),
            ("Keen.VRage.Library.Filesystem.FileSystemHelpers", "ToLowerInvariantCached"),
            ("Keen.VRage.Library.Filesystem.FileSystemHelpers", "NormalizePath"),
            ("Keen.VRage.Library.Filesystem.NativeFileSystem", "TryOpenReadSafeHandle"),
        }
    )
    {
        MethodInfo method =
            library.GetType(typeName, throwOnError: true)!.GetMethod(methodName, any)
            ?? throw new MissingMethodException(typeName, methodName);
        System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(method.MethodHandle);
        Console.WriteLine($"OK: prepared {typeName}.{methodName}");
    }

    Type helpers = library.GetType("Keen.VRage.Library.Filesystem.FileSystemHelpers", true)!;
    MethodInfo toLower = helpers.GetMethod("ToLowerInvariantCached", any)!;
    MethodInfo normalize = helpers.GetMethod("NormalizePath", any)!;
    Type nativeFsType = library.GetType("Keen.VRage.Library.Filesystem.NativeFileSystem", true)!;
    MethodInfo tryOpen = nativeFsType.GetMethod("TryOpenReadSafeHandle", any)!;

    string probeRoot = Path.Combine(
        Path.GetTempPath(),
        $"LinuxCompat-PathCaseProbe-{Environment.ProcessId}"
    );
    try
    {
        string mixedDir = Path.Combine(probeRoot, "SaveGames", "Default SE2 Online World");
        Directory.CreateDirectory(mixedDir);
        string mixedFile = Path.Combine(mixedDir, "SessionComponents.vrb");
        File.WriteAllText(mixedFile, "ok");

        string preserved = (string)toLower.Invoke(null, [mixedDir])!;
        if (preserved != mixedDir)
            throw new InvalidOperationException(
                $"ToLowerInvariantCached altered existing mixed-case path: expected '{mixedDir}', got '{preserved}'."
            );

        string resolved = (string)toLower.Invoke(null, [mixedFile.ToLowerInvariant()])!;
        if (resolved != mixedFile)
            throw new InvalidOperationException(
                $"ToLowerInvariantCached failed to resolve lowercase path: expected '{mixedFile}', got '{resolved}'."
            );

        string normalized = (string)normalize.Invoke(null, [@"Mixed\Sub\..\File.Def"])!;
        if (normalized != "Mixed/File.Def")
            throw new InvalidOperationException(
                $"NormalizePath returned '{normalized}', expected 'Mixed/File.Def'."
            );

        object nativeFs = Activator.CreateInstance(nativeFsType, nonPublic: true)!;
        Type optionsType = tryOpen.GetParameters()[3].ParameterType;
        object?[] openArgs =
        [
            mixedFile.ToLowerInvariant(),
            null,
            FileShare.Read,
            Enum.ToObject(optionsType, 0),
        ];
        bool opened = (bool)tryOpen.Invoke(nativeFs, openArgs)!;
        if (!opened || openArgs[1] is not IDisposable handle)
            throw new InvalidOperationException(
                "NativeFileSystem.TryOpenReadSafeHandle failed to open lowercase path to mixed-case file."
            );
        handle.Dispose();
        Console.WriteLine("OK: PathCasePrepatch resolved mixed-case paths and opened handle");
    }
    finally
    {
        if (Directory.Exists(probeRoot))
            Directory.Delete(probeRoot, recursive: true);
    }

    return library;
}

static void CheckNoPathCaseHarmonyPatches(Assembly library)
{
    const BindingFlags any =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

    foreach (
        (string typeName, string methodName) in new[]
        {
            ("Keen.VRage.Library.Filesystem.FileSystemHelpers", "ToLowerInvariantCached"),
            ("Keen.VRage.Library.Filesystem.FileSystemHelpers", "NormalizePath"),
            ("Keen.VRage.Library.Filesystem.NativeFileSystem", "TryOpenReadSafeHandle"),
        }
    )
    {
        MethodInfo method = library.GetType(typeName, true)!.GetMethod(methodName, any)!;
        if (Harmony.GetPatchInfo(method) != null)
            throw new InvalidOperationException(
                $"{typeName}.{methodName} still has a Harmony patch installed."
            );
    }
    Console.WriteLine("OK: no Harmony detours on prepatched VRage.Library path methods");
}
