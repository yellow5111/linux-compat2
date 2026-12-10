using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Voxels.NativeWrapper;

namespace ClientPlugin.Patches.PlatformGuards;

// SE2 4.1.1.90 changed IsoMesher_Calculate and IsoMesher_CalculateNormals to return a success bool and throws
// OutOfMemoryException("Native voxel mesher failed to allocate memory ...") when it is false. The Linux
// libVRage.Voxels.Native.so still exports them as void, so the managed side reads a leftover register as the result and
// voxel meshing fails at random while a world loads. These shims call the exports as void and report success, which is
// what 4.1.1.84 did. On a build whose exports still return void the call sites are untouched.
[HarmonyPatch]
[HarmonyPatchCategory("Finish")]
internal static unsafe class IsoMesherResultPatch
{
    private static readonly MethodInfo? NativeCalculate = AccessTools.Method(typeof(IsoMesher), "IsoMesher_Calculate");
    private static readonly MethodInfo? NativeNormals = AccessTools.Method(typeof(IsoMesher), "IsoMesher_CalculateNormals");
    private static nint _calculate, _normals;

    private static bool Prepare() => NativeCalculate?.ReturnType == typeof(bool) || NativeNormals?.ReturnType == typeof(bool);

    private static IEnumerable<MethodBase> TargetMethods() =>
        new[] { AccessTools.Method(typeof(IsoMesher), nameof(IsoMesher.Calculate)), AccessTools.Method(typeof(IsoMesher), "CalculateNormals") }
            .Where(m => m != null)!;

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
    {
        foreach (var instruction in code)
        {
            if (NativeCalculate?.ReturnType == typeof(bool) && instruction.Calls(NativeCalculate))
                instruction.operand = AccessTools.Method(typeof(IsoMesherResultPatch), nameof(Calculate));
            else if (NativeNormals?.ReturnType == typeof(bool) && instruction.Calls(NativeNormals))
                instruction.operand = AccessTools.Method(typeof(IsoMesherResultPatch), nameof(CalculateNormals));
            yield return instruction;
        }
    }

    // Resolved through the voxel assembly's own DllImport resolver, so it is the library the game itself loaded.
    private static nint Export(ref nint slot, string name)
    {
        if (slot != 0) return slot;
        if (!NativeLibrary.TryLoad("VRage.Voxels.Native.dll", typeof(IsoMesher).Assembly, null, out nint library))
            throw new DllNotFoundException("VRage.Voxels.Native");
        return slot = NativeLibrary.GetExport(library, name);
    }

    private static bool Calculate(nint mesh, Vector3I numSamples, byte* content, byte* material, AmbientOcclusionArgs aoArgs)
    {
        ((delegate* unmanaged<nint, Vector3I, byte*, byte*, AmbientOcclusionArgs, void>)Export(ref _calculate, "IsoMesher_Calculate"))(mesh, numSamples, content, material, aoArgs);
        return true;
    }

    private static bool CalculateNormals(nint mesh)
    {
        ((delegate* unmanaged<nint, void>)Export(ref _normals, "IsoMesher_CalculateNormals"))(mesh);
        return true;
    }
}
