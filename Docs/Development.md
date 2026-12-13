# Development

[← README](../README.md)

## Setup

The build finds the game in the standard Steam directories on its own. If yours is somewhere
else, create the git-ignored `Directory.Build.props.user` file in the repository root:

```xml
<Project>
    <PropertyGroup>
        <Game2>/path/to/SpaceEngineers2/Game2</Game2>
    </PropertyGroup>
</Project>
```

Load the plugin through a Pulsar development source, as below. Builds don't deploy anything
unless `Pulsar` is set in that file (for example to `$(HOME)/.config/Pulsar`) or passed as
`-p:Pulsar=...`. A deployed copy shows up as a separate local plugin and can shadow the
published one when the development source is disabled.

Register the repository as a Pulsar development source in
`~/.config/Pulsar/Modern/Sources/sources.xml`:

```xml
<LocalPlugin>
  <Name>linux-compat</Name>
  <Folder>/path/to/linux-compat2</Folder>
  <File>ClientPlugin/ClientPlugin.xml</File>
  <Enabled>true</Enabled>
</LocalPlugin>
```

Enable it in `~/.config/Pulsar/Modern/Profiles/Current.xml`:

```xml
<DevFolder>
  <LocalFolderConfig>
    <Id>linux-compat</Id>
    <DebugBuild>true</DebugBuild>
  </LocalFolderConfig>
</DevFolder>
```

Build the solution with:

```bash
dotnet build LinuxCompat.sln
```

That works the same on Windows and Linux. `dotnet clean LinuxCompat.sln` removes the build
output. There are no platform-specific build scripts in the repository.

With `Pulsar` set, the client project deploys `plugin.dll` and `plugin.xml` to
`<Pulsar>/Modern/Local/linux-compat`.

## Formatting

Install CSharpier once, then format the repository before each commit:

```bash
dotnet tool install -g csharpier
csharpier format .
```

`csharpier check .` verifies the formatting without touching any files. `.csharpierignore`
keeps CSharpier on C# source and off the build output.

## Verification

`Checks/InstallSmoke` installs the full `Finish` Harmony category against the shipped binaries.
That runs every transpiler and checks its IL anchors, all without starting the game. It also
applies the `VRage.Steam` Cecil rewrite and prepares the rewritten methods, and checks the
Stopwatch timestamp patches with an uptime past the vanilla overflow limit. The check fails when
the number of patched methods changes, so if you add or remove a patch, update the expected count
in `Checks/InstallSmoke/Program.cs`.

```bash
dotnet build Checks/InstallSmoke/InstallSmoke.csproj -p:Game2=/path/to/SpaceEngineers2/Game2
COMPlus_ReadyToRun=0 \
SE2_NATIVE_DIR=/dir/with/all/so/files \
PULSAR_LIBRARIES=/path/to/Pulsar/Libraries/Modern \
  dotnet Checks/InstallSmoke/bin/Debug/net10.0/InstallSmoke.dll \
  /path/to/SpaceEngineers2/Game2
```

`COMPlus_ReadyToRun=0` is required. Without it the types in the rewritten `VRage.Steam`
assembly do not resolve and the prepatch check fails.

The check requests FSR with the bundled FidelityFX loader. Run it again with
`--without-fsr` after the Game2 path to simulate an unloadable library. Both runs
check that the renderer's FSR and temporal upscaling flags agree with the effective
mode and that the player's stored settings stay intact.

## Game versions

LinuxCompat 1.1.8 targets SE2 4.2.0.1559 (Playtest). It still compiles against 4.1.1.97,
but 4.2 rewrote the flora renderer, so the 4.1 flora proxy fix is gone and players on
4.1.1.97 should stay on 1.1.7. SE2 4.2 also renamed the Havok wrapper exports of
`VRage.Physics.Native.dll` (`Hk*` to `vr*`), so the dependency archive needs a
`libVRage.Physics.Native.so` built from 4.2.
