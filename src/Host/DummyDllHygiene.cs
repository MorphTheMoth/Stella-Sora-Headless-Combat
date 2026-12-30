using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using dnlib.DotNet.Writer;
using UnityEngine.Playables;

namespace StellaSoraHeadless.Host;

/// <summary>
/// In-memory dnlib hygiene pass for Tier-3 fallback DummyDll assemblies loaded on demand.
/// Never writes anything back to the DummyDll directory.
/// </summary>
public static class DummyDllHygiene
{
    public static byte[] PatchInMemory(byte[] rawDll, string simpleName)
    {
        using var mod = ModuleDefMD.Load(rawDll);
        bool modified = false;

        foreach (var td in mod.GetTypes())
        {
            if (td.IsInterface)
                continue;

            // Globally strip InternalCall from non-runtime DummyDll methods so none ever throw SecurityException (ECall).
            foreach (var m in td.Methods)
            {
                if ((m.ImplAttributes & MethodImplAttributes.InternalCall) != 0 && !m.IsRuntime)
                {
                    m.ImplAttributes = (m.ImplAttributes & ~(MethodImplAttributes.InternalCall | MethodImplAttributes.Native | MethodImplAttributes.Unmanaged))
                                       | MethodImplAttributes.IL | MethodImplAttributes.Managed;
                    EmitDefaultStubBody(m);
                    modified = true;
                }
            }

            // Ensure ISerializationCallbackReceiver methods exist (fixes MarkerList, TrackAsset & subclasses).
            if (td.Interfaces.Any(i => i.Interface.FullName == "UnityEngine.ISerializationCallbackReceiver"))
            {
                modified |= EnsureEmptyVoidMethod(td, "OnBeforeSerialize", mod);
                modified |= EnsureEmptyVoidMethod(td, "OnAfterDeserialize", mod);
            }

            // Fix CheckAccessOnOverride / non-public OnBeforeSerialize & OnAfterDeserialize (fixes CinemachineVirtualCamera).
            foreach (var m in td.Methods)
            {
                if (!m.IsStatic && m.IsVirtual && (m.Name == "OnBeforeSerialize" || m.Name == "OnAfterDeserialize") && !m.IsPublic)
                {
                    m.Attributes = (m.Attributes & ~MethodAttributes.MemberAccessMask & ~MethodAttributes.CheckAccessOnOverride) | MethodAttributes.Public;
                    modified = true;
                }
            }

            // Ensure every method declared on same-assembly interfaces has a virtual stub implementation.
            foreach (var impl in td.Interfaces)
            {
                if (impl.Interface is not TypeDef iface || !iface.IsInterface)
                    continue;
                foreach (var im in iface.Methods)
                {
                    if (im.IsStatic || im.MethodSig == null) continue;
                    string imSig = string.Join(",", im.MethodSig.Params.Select(p => p.FullName));
                    bool found = false;
                    for (var cur = td; cur != null; cur = cur.BaseType as TypeDef)
                    {
                        if (cur.Methods.Any(m => m.Name == im.Name && !m.IsStatic && m.MethodSig != null && string.Join(",", m.MethodSig.Params.Select(p => p.FullName)) == imSig))
                        {
                            found = true;
                            break;
                        }
                    }
                    if (found) continue;
                    modified |= EnsureDefaultMethod(td, im.Name.String, im.MethodSig.RetType, mod, im.MethodSig.Params.ToArray());
                }
            }

            // Ensure UnityEngine.UI.Graphic implements ICanvasElement.get_transform() via Component.get_transform().
            if (td.FullName == "UnityEngine.UI.Graphic")
            {
                if (!td.Methods.Any(m => m.Name == "get_transform" && !m.IsStatic))
                {
                    var coreRef = mod.GetAssemblyRefs().FirstOrDefault(a => a.Name == "UnityEngine.CoreModule");
                    if (coreRef != null)
                    {
                        var transformRef = new TypeRefUser(mod, "UnityEngine", "Transform", coreRef);
                        var compRef = new TypeRefUser(mod, "UnityEngine", "Component", coreRef);
                        var sig = MethodSig.CreateInstance(new ClassSig(transformRef));
                        var baseGetTr = new MemberRefUser(mod, "get_transform", sig, compRef);
                        var m = new MethodDefUser("get_transform", sig, MethodImplAttributes.IL,
                            MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig | MethodAttributes.NewSlot);
                        m.Body = new CilBody();
                        m.Body.Instructions.Add(OpCodes.Ldarg_0.ToInstruction());
                        m.Body.Instructions.Add(OpCodes.Call.ToInstruction(baseGetTr));
                        m.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
                        td.Methods.Add(m);
                        modified = true;
                    }
                }
            }

            // Forward UnityEngine.UI.Extensions.ExtensionMethods.GetOrAddComponent<T>(GameObject) to GameObjectExtensions.AddOrGetComponent<T>.
            if (td.FullName == "UnityEngine.UI.Extensions.ExtensionMethods")
            {
                var addOrGetMi = typeof(GameObjectExtensions).GetMethod("AddOrGetComponent");
                if (addOrGetMi != null)
                {
                    foreach (var m in td.Methods)
                    {
                        if (m.Name == "GetOrAddComponent" && m.IsStatic && m.GenericParameters.Count == 1 &&
                            m.Parameters.Count == 1 && m.Parameters[0].Type.FullName == "UnityEngine.GameObject")
                        {
                            var imported = (IMethodDefOrRef)mod.Import(addOrGetMi);
                            var spec = new MethodSpecUser(imported, new GenericInstMethodSig(new GenericMVar(0)));
                            m.Body = new CilBody();
                            m.Body.Instructions.Add(OpCodes.Ldarg_0.ToInstruction());
                            m.Body.Instructions.Add(OpCodes.Call.ToInstruction(spec));
                            m.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
                            modified = true;
                        }
                    }
                }
            }

            // Patch Unity.Mathematics.math helpers called directly by combat formulas.
            if (td.FullName == "Unity.Mathematics.math")
                modified |= PatchUnityMathematicsMath(td, mod);

            // Patch Unity.Mathematics vector/quaternion implicit conversions from UnityEngine types.
            if (td.FullName == "Unity.Mathematics.float2")
                modified |= PatchFloat2Implicit(td, mod);
            else if (td.FullName == "Unity.Mathematics.float3")
                modified |= PatchFloat3Implicit(td, mod);
            else if (td.FullName == "Unity.Mathematics.quaternion")
                modified |= PatchQuaternionImplicit(td, mod);

            // Forward PlayableDirector lifecycle/state/events to managed PlayableDirectorBridge.
            if (td.FullName == "UnityEngine.Playables.PlayableDirector")
                modified |= PatchPlayableDirector(td, mod);

            // Patch Unity.Timeline TrackAsset & TimelineClip read helpers.
            if (td.FullName == "UnityEngine.Timeline.TrackAsset")
                modified |= PatchTrackAsset(td, mod);
            else if (td.FullName == "UnityEngine.Timeline.TimelineClip")
                modified |= PatchTimelineClip(td, mod);
            else if (td.FullName == "SRPPostProcessVolumeExtensions")
                modified |= PatchSRPPostProcessVolumeExtensions(td, mod);
            else if (td.FullName == "UnityEngine.Rendering.Volume")
                modified |= PatchUnityRenderingVolume(td, mod);
            else if (td.FullName == "OcclusionRendererManager")
                modified |= PatchLazyStaticSingletonGetter(td, "get_Instance", "__headlessInstance", mod);
            else if (td.FullName == "Game.Graphics.HighlightOutliner.Outlinable")
                modified |= PatchLazyInstanceGetter(td, "get_OutlineParameters", "__headlessOutlineParameters", mod);
            else if (td.FullName == "Game.Graphics.Overdrawer.Overdrawable")
                modified |= PatchOverdrawable(td, mod);
            else if (td.FullName == "Cinemachine.CinemachineVirtualCamera")
                modified |= PatchCinemachineVirtualCamera(td, mod);

            if (td.IsAbstract)
                continue;

            // Chain base..ctor() on ret-only instance constructors when base has a default ctor.
            if (!td.IsValueType && td.BaseType != null)
            {
                foreach (var m in td.Methods)
                {
                    if (m.Name == ".ctor" && !m.IsStatic && m.HasBody && m.Body.Instructions.Count == 1 && m.Body.Instructions[0].OpCode == OpCodes.Ret)
                    {
                        IMethod baseCtor = FindDefaultBaseCtor(td, mod);
                        if (baseCtor != null)
                        {
                            m.Body.Instructions.Insert(0, OpCodes.Ldarg_0.ToInstruction());
                            m.Body.Instructions.Insert(1, OpCodes.Call.ToInstruction(baseCtor));
                            modified = true;
                        }
                    }
                }
            }
        }

        if (mod.Assembly?.Name == "DOTween" || mod.GetAssemblyRefs().Any(a => a.Name == "DOTween"))
            modified |= PatchDOTweenModule(mod);

        if (!modified)
            return rawDll;

        using var ms = new MemoryStream();
        var opts = new ModuleWriterOptions(mod) { Logger = DummyLogger.NoThrowInstance };
        mod.Write(ms, opts);
        return ms.ToArray();
    }

    private static bool PatchUnityMathematicsMath(TypeDef td, ModuleDefMD mod)
    {
        bool changed = false;
        foreach (var m in td.Methods)
        {
            if (!m.IsStatic) continue;
            var ps = m.MethodSig?.Params;
            if (ps == null) continue;
            var ret = m.ReturnType.ElementType;

            if (m.Name == "clamp" && ps.Count == 3 &&
                (ret is ElementType.I8 or ElementType.I4 or ElementType.R4) &&
                ps[0].ElementType == ret && ps[1].ElementType == ret && ps[2].ElementType == ret)
            {
                m.Body = new CilBody();
                var il = m.Body.Instructions;
                var checkMax = OpCodes.Ldarg_0.ToInstruction();
                var retMax = OpCodes.Ldarg_2.ToInstruction();
                var retVal = OpCodes.Ldarg_0.ToInstruction();
                // if (x < a) return a;
                il.Add(OpCodes.Ldarg_0.ToInstruction());
                il.Add(OpCodes.Ldarg_1.ToInstruction());
                il.Add(OpCodes.Bge_S.ToInstruction(checkMax));
                il.Add(OpCodes.Ldarg_1.ToInstruction());
                il.Add(OpCodes.Ret.ToInstruction());
                // if (x > b) return b;
                il.Add(checkMax);
                il.Add(OpCodes.Ldarg_2.ToInstruction());
                il.Add(OpCodes.Ble_S.ToInstruction(retVal));
                il.Add(retMax);
                il.Add(OpCodes.Ret.ToInstruction());
                il.Add(retVal);
                il.Add(OpCodes.Ret.ToInstruction());
                changed = true;
            }
            else if (m.Name == "max" && ps.Count == 2 &&
                     (ret is ElementType.I8 or ElementType.I4 or ElementType.R4) &&
                     ps[0].ElementType == ret && ps[1].ElementType == ret)
            {
                m.Body = new CilBody();
                var il = m.Body.Instructions;
                var retY = OpCodes.Ldarg_1.ToInstruction();
                il.Add(OpCodes.Ldarg_0.ToInstruction());
                il.Add(OpCodes.Ldarg_1.ToInstruction());
                il.Add(OpCodes.Ble_S.ToInstruction(retY));
                il.Add(OpCodes.Ldarg_0.ToInstruction());
                il.Add(OpCodes.Ret.ToInstruction());
                il.Add(retY);
                il.Add(OpCodes.Ret.ToInstruction());
                changed = true;
            }
            else if (m.Name == "min" && ps.Count == 2 &&
                     (ret is ElementType.I8 or ElementType.I4 or ElementType.R4) &&
                     ps[0].ElementType == ret && ps[1].ElementType == ret)
            {
                m.Body = new CilBody();
                var il = m.Body.Instructions;
                var retY = OpCodes.Ldarg_1.ToInstruction();
                il.Add(OpCodes.Ldarg_0.ToInstruction());
                il.Add(OpCodes.Ldarg_1.ToInstruction());
                il.Add(OpCodes.Bge_S.ToInstruction(retY));
                il.Add(OpCodes.Ldarg_0.ToInstruction());
                il.Add(OpCodes.Ret.ToInstruction());
                il.Add(retY);
                il.Add(OpCodes.Ret.ToInstruction());
                changed = true;
            }
            else if (m.Name == "ceil" && ps.Count == 1 && ret == ElementType.R8 && ps[0].ElementType == ElementType.R8)
            {
                var mi = mod.Import(typeof(Math).GetMethod(nameof(Math.Ceiling), new[] { typeof(double) }));
                m.Body = new CilBody();
                m.Body.Instructions.Add(OpCodes.Ldarg_0.ToInstruction());
                m.Body.Instructions.Add(OpCodes.Call.ToInstruction(mi));
                m.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
                changed = true;
            }
            else if (m.Name == "floor" && ps.Count == 1 && ret == ElementType.R8 && ps[0].ElementType == ElementType.R8)
            {
                var mi = mod.Import(typeof(Math).GetMethod(nameof(Math.Floor), new[] { typeof(double) }));
                m.Body = new CilBody();
                m.Body.Instructions.Add(OpCodes.Ldarg_0.ToInstruction());
                m.Body.Instructions.Add(OpCodes.Call.ToInstruction(mi));
                m.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
                changed = true;
            }
            else if (m.Name == "round" && ps.Count == 1 && ret == ElementType.R8 && ps[0].ElementType == ElementType.R8)
            {
                var mi = mod.Import(typeof(Math).GetMethod(nameof(Math.Round), new[] { typeof(double) }));
                m.Body = new CilBody();
                m.Body.Instructions.Add(OpCodes.Ldarg_0.ToInstruction());
                m.Body.Instructions.Add(OpCodes.Call.ToInstruction(mi));
                m.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
                changed = true;
            }
            else if (m.Name == "abs" && ps.Count == 1 && ret == ElementType.I8 && ps[0].ElementType == ElementType.I8)
            {
                var mi = mod.Import(typeof(Math).GetMethod(nameof(Math.Abs), new[] { typeof(long) }));
                m.Body = new CilBody();
                m.Body.Instructions.Add(OpCodes.Ldarg_0.ToInstruction());
                m.Body.Instructions.Add(OpCodes.Call.ToInstruction(mi));
                m.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
                changed = true;
            }
        }
        return changed;
    }

    private static bool PatchFloat2Implicit(TypeDef td, ModuleDefMD mod)
    {
        var fx = td.FindField("x");
        var fy = td.FindField("y");
        if (fx == null || fy == null) return false;
        var coreRef = mod.GetAssemblyRefs().FirstOrDefault(a => a.Name == "UnityEngine.CoreModule");
        if (coreRef == null) return false;
        var vec2Ref = new TypeRefUser(mod, "UnityEngine", "Vector2", coreRef);
        var vx = new MemberRefUser(mod, "x", new FieldSig(mod.CorLibTypes.Single), vec2Ref);
        var vy = new MemberRefUser(mod, "y", new FieldSig(mod.CorLibTypes.Single), vec2Ref);

        bool changed = false;
        foreach (var m in td.Methods)
        {
            if (m.IsStatic && m.Name == "op_Implicit" && m.MethodSig?.Params.Count == 1 &&
                m.MethodSig.Params[0].FullName == "UnityEngine.Vector2" &&
                m.ReturnType.FullName == "Unity.Mathematics.float2")
            {
                var loc = new Local(m.ReturnType);
                m.Body = new CilBody { InitLocals = true };
                m.Body.Variables.Add(loc);
                var il = m.Body.Instructions;
                il.Add(OpCodes.Ldloca_S.ToInstruction(loc));
                il.Add(OpCodes.Initobj.ToInstruction(td));
                il.Add(OpCodes.Ldloca_S.ToInstruction(loc));
                il.Add(OpCodes.Ldarg_0.ToInstruction());
                il.Add(OpCodes.Ldfld.ToInstruction(vx));
                il.Add(OpCodes.Stfld.ToInstruction(fx));
                il.Add(OpCodes.Ldloca_S.ToInstruction(loc));
                il.Add(OpCodes.Ldarg_0.ToInstruction());
                il.Add(OpCodes.Ldfld.ToInstruction(vy));
                il.Add(OpCodes.Stfld.ToInstruction(fy));
                il.Add(OpCodes.Ldloc_S.ToInstruction(loc));
                il.Add(OpCodes.Ret.ToInstruction());
                changed = true;
            }
        }
        return changed;
    }

    private static bool PatchFloat3Implicit(TypeDef td, ModuleDefMD mod)
    {
        var fx = td.FindField("x");
        var fy = td.FindField("y");
        var fz = td.FindField("z");
        if (fx == null || fy == null || fz == null) return false;
        var coreRef = mod.GetAssemblyRefs().FirstOrDefault(a => a.Name == "UnityEngine.CoreModule");
        if (coreRef == null) return false;
        var vec3Ref = new TypeRefUser(mod, "UnityEngine", "Vector3", coreRef);
        var vx = new MemberRefUser(mod, "x", new FieldSig(mod.CorLibTypes.Single), vec3Ref);
        var vy = new MemberRefUser(mod, "y", new FieldSig(mod.CorLibTypes.Single), vec3Ref);
        var vz = new MemberRefUser(mod, "z", new FieldSig(mod.CorLibTypes.Single), vec3Ref);

        bool changed = false;
        foreach (var m in td.Methods)
        {
            if (m.IsStatic && m.Name == "op_Implicit" && m.MethodSig?.Params.Count == 1 &&
                m.MethodSig.Params[0].FullName == "UnityEngine.Vector3" &&
                m.ReturnType.FullName == "Unity.Mathematics.float3")
            {
                var loc = new Local(m.ReturnType);
                m.Body = new CilBody { InitLocals = true };
                m.Body.Variables.Add(loc);
                var il = m.Body.Instructions;
                il.Add(OpCodes.Ldloca_S.ToInstruction(loc));
                il.Add(OpCodes.Initobj.ToInstruction(td));
                il.Add(OpCodes.Ldloca_S.ToInstruction(loc));
                il.Add(OpCodes.Ldarg_0.ToInstruction());
                il.Add(OpCodes.Ldfld.ToInstruction(vx));
                il.Add(OpCodes.Stfld.ToInstruction(fx));
                il.Add(OpCodes.Ldloca_S.ToInstruction(loc));
                il.Add(OpCodes.Ldarg_0.ToInstruction());
                il.Add(OpCodes.Ldfld.ToInstruction(vy));
                il.Add(OpCodes.Stfld.ToInstruction(fy));
                il.Add(OpCodes.Ldloca_S.ToInstruction(loc));
                il.Add(OpCodes.Ldarg_0.ToInstruction());
                il.Add(OpCodes.Ldfld.ToInstruction(vz));
                il.Add(OpCodes.Stfld.ToInstruction(fz));
                il.Add(OpCodes.Ldloc_S.ToInstruction(loc));
                il.Add(OpCodes.Ret.ToInstruction());
                changed = true;
            }
        }
        return changed;
    }

    private static bool PatchQuaternionImplicit(TypeDef td, ModuleDefMD mod)
    {
        var valueField = td.FindField("value");
        var float4Td = mod.Find("Unity.Mathematics.float4", false);
        var f4x = float4Td?.FindField("x");
        var f4y = float4Td?.FindField("y");
        var f4z = float4Td?.FindField("z");
        var f4w = float4Td?.FindField("w");
        if (valueField == null || f4x == null || f4y == null || f4z == null || f4w == null) return false;
        var coreRef = mod.GetAssemblyRefs().FirstOrDefault(a => a.Name == "UnityEngine.CoreModule");
        if (coreRef == null) return false;
        var qRef = new TypeRefUser(mod, "UnityEngine", "Quaternion", coreRef);
        var qx = new MemberRefUser(mod, "x", new FieldSig(mod.CorLibTypes.Single), qRef);
        var qy = new MemberRefUser(mod, "y", new FieldSig(mod.CorLibTypes.Single), qRef);
        var qz = new MemberRefUser(mod, "z", new FieldSig(mod.CorLibTypes.Single), qRef);
        var qw = new MemberRefUser(mod, "w", new FieldSig(mod.CorLibTypes.Single), qRef);

        bool changed = false;
        foreach (var m in td.Methods)
        {
            if (m.IsStatic && m.Name == "op_Implicit" && m.MethodSig?.Params.Count == 1 &&
                m.MethodSig.Params[0].FullName == "UnityEngine.Quaternion" &&
                m.ReturnType.FullName == "Unity.Mathematics.quaternion")
            {
                var loc = new Local(m.ReturnType);
                m.Body = new CilBody { InitLocals = true };
                m.Body.Variables.Add(loc);
                var il = m.Body.Instructions;
                il.Add(OpCodes.Ldloca_S.ToInstruction(loc));
                il.Add(OpCodes.Initobj.ToInstruction(td));
                foreach (var (qf, ff) in new[] { (qx, f4x), (qy, f4y), (qz, f4z), (qw, f4w) })
                {
                    il.Add(OpCodes.Ldloca_S.ToInstruction(loc));
                    il.Add(OpCodes.Ldflda.ToInstruction(valueField));
                    il.Add(OpCodes.Ldarg_0.ToInstruction());
                    il.Add(OpCodes.Ldfld.ToInstruction(qf));
                    il.Add(OpCodes.Stfld.ToInstruction(ff));
                }
                il.Add(OpCodes.Ldloc_S.ToInstruction(loc));
                il.Add(OpCodes.Ret.ToInstruction());
                changed = true;
            }
        }
        return changed;
    }

    private static bool PatchPlayableDirector(TypeDef td, ModuleDefMD mod)
    {
        var bridge = typeof(PlayableDirectorBridge);
        bool changed = false;

        void Forward(string methodName, int paramCount, string bridgeName)
        {
            var target = td.Methods.FirstOrDefault(m =>
                !m.IsStatic && m.Name.String == methodName && (m.MethodSig?.Params.Count ?? 0) == paramCount);
            var mi = bridge.GetMethod(bridgeName, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
            if (target == null || mi == null) return;
            var imported = mod.Import(mi);
            target.Body = new CilBody();
            var il = target.Body.Instructions;
            il.Add(OpCodes.Ldarg_0.ToInstruction());
            for (int i = 1; i <= paramCount; i++)
                il.Add(Instruction.Create(OpCodes.Ldarg, target.Parameters[i]));
            il.Add(OpCodes.Call.ToInstruction(imported));
            il.Add(OpCodes.Ret.ToInstruction());
            changed = true;
        }

        Forward("get_state", 0, nameof(PlayableDirectorBridge.GetState));
        Forward("get_duration", 0, nameof(PlayableDirectorBridge.GetDuration));
        Forward("get_time", 0, nameof(PlayableDirectorBridge.GetTime));
        Forward("set_time", 1, nameof(PlayableDirectorBridge.SetTime));
        Forward("get_initialTime", 0, nameof(PlayableDirectorBridge.GetInitialTime));
        Forward("set_initialTime", 1, nameof(PlayableDirectorBridge.SetInitialTime));
        Forward("get_extrapolationMode", 0, nameof(PlayableDirectorBridge.GetExtrapolationMode));
        Forward("set_extrapolationMode", 1, nameof(PlayableDirectorBridge.SetExtrapolationMode));
        Forward("get_timeUpdateMode", 0, nameof(PlayableDirectorBridge.GetTimeUpdateMode));
        Forward("set_timeUpdateMode", 1, nameof(PlayableDirectorBridge.SetTimeUpdateMode));
        Forward("get_playableAsset", 0, nameof(PlayableDirectorBridge.GetPlayableAsset));
        Forward("set_playableAsset", 1, nameof(PlayableDirectorBridge.SetPlayableAsset));
        Forward("Play", 0, nameof(PlayableDirectorBridge.Play));
        Forward("Stop", 0, nameof(PlayableDirectorBridge.Stop));
        Forward("Pause", 0, nameof(PlayableDirectorBridge.Pause));
        Forward("Resume", 0, nameof(PlayableDirectorBridge.Resume));
        Forward("add_played", 1, nameof(PlayableDirectorBridge.AddPlayed));
        Forward("remove_played", 1, nameof(PlayableDirectorBridge.RemovePlayed));
        Forward("add_paused", 1, nameof(PlayableDirectorBridge.AddPaused));
        Forward("remove_paused", 1, nameof(PlayableDirectorBridge.RemovePaused));
        Forward("add_stopped", 1, nameof(PlayableDirectorBridge.AddStopped));
        Forward("remove_stopped", 1, nameof(PlayableDirectorBridge.RemoveStopped));
        Forward("SetGenericBinding", 2, nameof(PlayableDirectorBridge.SetGenericBinding));
        Forward("GetGenericBinding", 1, nameof(PlayableDirectorBridge.GetGenericBinding));
        return changed;
    }

    private static bool PatchTrackAsset(TypeDef td, ModuleDefMD mod)
    {
        bool changed = false;
        var emptyMi = typeof(Array).GetMethod(nameof(Array.Empty), System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
        if (emptyMi == null) return false;
        var importedEmpty = (IMethodDefOrRef)mod.Import(emptyMi);

        var getClips = td.Methods.FirstOrDefault(m => !m.IsStatic && m.Name == "GetClips" && (m.MethodSig?.Params.Count ?? 0) == 0);
        var clipTd = mod.Find("UnityEngine.Timeline.TimelineClip", false);
        if (getClips != null && clipTd != null)
        {
            var spec = new MethodSpecUser(importedEmpty, new GenericInstMethodSig(new ClassSig(clipTd)));
            getClips.Body = new CilBody();
            getClips.Body.Instructions.Add(OpCodes.Call.ToInstruction(spec));
            getClips.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
            changed = true;
        }

        var getMarkers = td.Methods.FirstOrDefault(m => !m.IsStatic && m.Name == "GetMarkers" && (m.MethodSig?.Params.Count ?? 0) == 0);
        var markerTd = mod.Find("UnityEngine.Timeline.IMarker", false);
        if (getMarkers != null && markerTd != null)
        {
            var spec = new MethodSpecUser(importedEmpty, new GenericInstMethodSig(new ClassSig(markerTd)));
            getMarkers.Body = new CilBody();
            getMarkers.Body.Instructions.Add(OpCodes.Call.ToInstruction(spec));
            getMarkers.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
            changed = true;
        }

        return changed;
    }

    private static bool PatchTimelineClip(TypeDef td, ModuleDefMD mod)
    {
        bool changed = false;
        var displayNameField = td.FindField("m_DisplayName");
        var getDisplayName = td.Methods.FirstOrDefault(m => !m.IsStatic && m.Name == "get_displayName" && (m.MethodSig?.Params.Count ?? 0) == 0);
        if (displayNameField != null && getDisplayName != null)
        {
            getDisplayName.Body = new CilBody();
            var il = getDisplayName.Body.Instructions;
            var retInstr = OpCodes.Ret.ToInstruction();
            il.Add(OpCodes.Ldarg_0.ToInstruction());
            il.Add(OpCodes.Ldfld.ToInstruction(displayNameField));
            il.Add(OpCodes.Dup.ToInstruction());
            il.Add(OpCodes.Brtrue_S.ToInstruction(retInstr));
            il.Add(OpCodes.Pop.ToInstruction());
            il.Add(OpCodes.Ldstr.ToInstruction(string.Empty));
            il.Add(retInstr);
            changed = true;
        }

        var startField = td.FindField("m_Start");
        var durField = td.FindField("m_Duration");
        var getEnd = td.Methods.FirstOrDefault(m => !m.IsStatic && m.Name == "get_end" && (m.MethodSig?.Params.Count ?? 0) == 0);
        if (startField != null && durField != null && getEnd != null)
        {
            getEnd.Body = new CilBody();
            var il = getEnd.Body.Instructions;
            il.Add(OpCodes.Ldarg_0.ToInstruction());
            il.Add(OpCodes.Ldfld.ToInstruction(startField));
            il.Add(OpCodes.Ldarg_0.ToInstruction());
            il.Add(OpCodes.Ldfld.ToInstruction(durField));
            il.Add(OpCodes.Add.ToInstruction());
            il.Add(OpCodes.Ret.ToInstruction());
            changed = true;
        }

        return changed;
    }

    private static bool PatchSRPPostProcessVolumeExtensions(TypeDef td, ModuleDefMD mod)
    {
        var m = td.Methods.FirstOrDefault(x =>
            x.IsStatic && x.Name == "QuickCreatePostProcessVolume" && (x.MethodSig?.Params.Count ?? 0) == 5);
        if (m == null) return false;

        var goCtorMi = typeof(UnityEngine.GameObject).GetConstructor(new[] { typeof(string) });
        var setLayerMi = typeof(UnityEngine.GameObject).GetProperty(nameof(UnityEngine.GameObject.layer))?.SetMethod;
        var getTransformMi = typeof(UnityEngine.GameObject).GetProperty(nameof(UnityEngine.GameObject.transform))?.GetMethod;
        var setParentMi = typeof(UnityEngine.Transform).GetMethod(nameof(UnityEngine.Transform.SetParent), new[] { typeof(UnityEngine.Transform), typeof(bool) });
        var addCompMi = typeof(UnityEngine.GameObject).GetMethod(nameof(UnityEngine.GameObject.AddComponent), new[] { typeof(Type) });
        var getTypeFromHandleMi = typeof(Type).GetMethod(nameof(Type.GetTypeFromHandle), new[] { typeof(RuntimeTypeHandle) });
        if (goCtorMi == null || setLayerMi == null || getTransformMi == null || setParentMi == null || addCompMi == null || getTypeFromHandleMi == null)
            return false;

        var goCtor = mod.Import(goCtorMi);
        var setLayer = mod.Import(setLayerMi);
        var getTransform = mod.Import(getTransformMi);
        var setParent = mod.Import(setParentMi);
        var addComp = mod.Import(addCompMi);
        var getTypeFromHandle = mod.Import(getTypeFromHandleMi);

        var volRef = m.ReturnType.ToTypeDefOrRef();
        var profileSig = m.MethodSig.Params[3];
        var isGlobalFld = new MemberRefUser(mod, "isGlobal", new FieldSig(mod.CorLibTypes.Boolean), volRef);
        var priorityFld = new MemberRefUser(mod, "priority", new FieldSig(mod.CorLibTypes.Single), volRef);
        var sharedProfileFld = new MemberRefUser(mod, "sharedProfile", new FieldSig(profileSig), volRef);
        var setProfileM = new MemberRefUser(mod, "set_profile", MethodSig.CreateInstance(mod.CorLibTypes.Void, profileSig), volRef);

        var goLoc = new Local(mod.ImportAsTypeSig(typeof(UnityEngine.GameObject)));
        var volLoc = new Local(m.ReturnType);
        var body = new CilBody { InitLocals = true };
        body.Variables.Add(goLoc);
        body.Variables.Add(volLoc);
        var il = body.Instructions;

        // var go = new GameObject("HeadlessPostProcessVolume");
        il.Add(OpCodes.Ldstr.ToInstruction("HeadlessPostProcessVolume"));
        il.Add(OpCodes.Newobj.ToInstruction(goCtor));
        il.Add(OpCodes.Stloc_S.ToInstruction(goLoc));
        // go.layer = layer;
        il.Add(OpCodes.Ldloc_S.ToInstruction(goLoc));
        il.Add(OpCodes.Ldarg_1.ToInstruction());
        il.Add(OpCodes.Callvirt.ToInstruction(setLayer));
        // if (parent != null) go.transform.SetParent(parent, false);
        var skipParent = OpCodes.Ldloc_S.ToInstruction(goLoc);
        var parentParam = m.Parameters[4];
        il.Add(Instruction.Create(OpCodes.Ldarg, parentParam));
        il.Add(OpCodes.Brfalse_S.ToInstruction(skipParent));
        il.Add(OpCodes.Ldloc_S.ToInstruction(goLoc));
        il.Add(OpCodes.Callvirt.ToInstruction(getTransform));
        il.Add(Instruction.Create(OpCodes.Ldarg, parentParam));
        il.Add(OpCodes.Ldc_I4_0.ToInstruction());
        il.Add(OpCodes.Callvirt.ToInstruction(setParent));
        // var vol = (Volume)go.AddComponent(typeof(Volume));
        il.Add(skipParent);
        il.Add(OpCodes.Ldtoken.ToInstruction(volRef));
        il.Add(OpCodes.Call.ToInstruction(getTypeFromHandle));
        il.Add(OpCodes.Callvirt.ToInstruction(addComp));
        il.Add(OpCodes.Castclass.ToInstruction(volRef));
        il.Add(OpCodes.Stloc_S.ToInstruction(volLoc));
        // vol.isGlobal = isGlobal; vol.priority = priority; vol.sharedProfile = profile; vol.set_profile(profile);
        il.Add(OpCodes.Ldloc_S.ToInstruction(volLoc));
        il.Add(OpCodes.Ldarg_0.ToInstruction());
        il.Add(OpCodes.Stfld.ToInstruction(isGlobalFld));
        il.Add(OpCodes.Ldloc_S.ToInstruction(volLoc));
        il.Add(OpCodes.Ldarg_2.ToInstruction());
        il.Add(OpCodes.Stfld.ToInstruction(priorityFld));
        il.Add(OpCodes.Ldloc_S.ToInstruction(volLoc));
        il.Add(OpCodes.Ldarg_3.ToInstruction());
        il.Add(OpCodes.Stfld.ToInstruction(sharedProfileFld));
        il.Add(OpCodes.Ldloc_S.ToInstruction(volLoc));
        il.Add(OpCodes.Ldarg_3.ToInstruction());
        il.Add(OpCodes.Callvirt.ToInstruction(setProfileM));
        il.Add(OpCodes.Ldloc_S.ToInstruction(volLoc));
        il.Add(OpCodes.Ret.ToInstruction());

        m.Body = body;
        return true;
    }

    private static bool PatchUnityRenderingVolume(TypeDef td, ModuleDefMD mod)
    {
        var internalProfile = td.FindField("m_InternalProfile");
        var sharedProfile = td.FindField("sharedProfile");
        var getProfile = td.Methods.FirstOrDefault(x => !x.IsStatic && x.Name == "get_profile" && (x.MethodSig?.Params.Count ?? 0) == 0);
        var setProfile = td.Methods.FirstOrDefault(x => !x.IsStatic && x.Name == "set_profile" && (x.MethodSig?.Params.Count ?? 0) == 1);
        if (internalProfile == null || sharedProfile == null || getProfile == null || setProfile == null)
            return false;

        var getTypeFromHandleMi = typeof(Type).GetMethod(nameof(Type.GetTypeFromHandle), new[] { typeof(RuntimeTypeHandle) });
        var createInstMi = typeof(UnityEngine.ScriptableObject).GetMethod(nameof(UnityEngine.ScriptableObject.CreateInstance), new[] { typeof(Type) });
        if (getTypeFromHandleMi == null || createInstMi == null)
            return false;

        var getTypeFromHandle = mod.Import(getTypeFromHandleMi);
        var createInst = mod.Import(createInstMi);
        var profileTypeRef = getProfile.ReturnType.ToTypeDefOrRef();

        // set_profile: m_InternalProfile = value;
        var setBody = new CilBody();
        setBody.Instructions.Add(OpCodes.Ldarg_0.ToInstruction());
        setBody.Instructions.Add(OpCodes.Ldarg_1.ToInstruction());
        setBody.Instructions.Add(OpCodes.Stfld.ToInstruction(internalProfile));
        setBody.Instructions.Add(OpCodes.Ret.ToInstruction());
        setProfile.Body = setBody;

        // get_profile: m_InternalProfile ?? sharedProfile ?? (m_InternalProfile = (VolumeProfile)ScriptableObject.CreateInstance(typeof(VolumeProfile)));
        var loc = new Local(getProfile.ReturnType);
        var getBody = new CilBody { InitLocals = true };
        getBody.Variables.Add(loc);
        var il = getBody.Instructions;
        var done = OpCodes.Ldloc_S.ToInstruction(loc);

        il.Add(OpCodes.Ldarg_0.ToInstruction());
        il.Add(OpCodes.Ldfld.ToInstruction(internalProfile));
        il.Add(OpCodes.Stloc_S.ToInstruction(loc));
        il.Add(OpCodes.Ldloc_S.ToInstruction(loc));
        il.Add(OpCodes.Brtrue_S.ToInstruction(done));

        il.Add(OpCodes.Ldarg_0.ToInstruction());
        il.Add(OpCodes.Ldfld.ToInstruction(sharedProfile));
        il.Add(OpCodes.Stloc_S.ToInstruction(loc));
        il.Add(OpCodes.Ldloc_S.ToInstruction(loc));
        il.Add(OpCodes.Brtrue_S.ToInstruction(done));

        il.Add(OpCodes.Ldtoken.ToInstruction(profileTypeRef));
        il.Add(OpCodes.Call.ToInstruction(getTypeFromHandle));
        il.Add(OpCodes.Call.ToInstruction(createInst));
        il.Add(OpCodes.Castclass.ToInstruction(profileTypeRef));
        il.Add(OpCodes.Stloc_S.ToInstruction(loc));
        il.Add(OpCodes.Ldarg_0.ToInstruction());
        il.Add(OpCodes.Ldloc_S.ToInstruction(loc));
        il.Add(OpCodes.Stfld.ToInstruction(internalProfile));

        il.Add(done);
        il.Add(OpCodes.Ret.ToInstruction());
        getProfile.Body = getBody;
        return true;
    }

    private static bool PatchOverdrawable(TypeDef td, ModuleDefMD mod)
    {
        bool changed = false;

        var renderersField = td.FindField("renderers");
        var ctor = td.Methods.FirstOrDefault(m => m.Name == ".ctor" && !m.IsStatic && (m.MethodSig?.Params.Count ?? 0) == 0);
        if (renderersField != null && ctor != null && renderersField.FieldType is GenericInstSig listSig)
        {
            var baseCtor = FindDefaultBaseCtor(td, mod);
            var listCtorRef = new MemberRefUser(mod, ".ctor", MethodSig.CreateInstance(mod.CorLibTypes.Void), new TypeSpecUser(listSig));
            var body = new CilBody();
            if (baseCtor != null)
            {
                body.Instructions.Add(OpCodes.Ldarg_0.ToInstruction());
                body.Instructions.Add(OpCodes.Call.ToInstruction(baseCtor));
            }
            body.Instructions.Add(OpCodes.Ldarg_0.ToInstruction());
            body.Instructions.Add(OpCodes.Newobj.ToInstruction(listCtorRef));
            body.Instructions.Add(OpCodes.Stfld.ToInstruction(renderersField));
            body.Instructions.Add(OpCodes.Ret.ToInstruction());
            ctor.Body = body;
            changed = true;
        }

        var instancesField = td.FindField("Instances");
        if (instancesField != null && instancesField.IsStatic && instancesField.FieldType is GenericInstSig hsSig)
        {
            var cctor = td.Methods.FirstOrDefault(m => m.Name == ".cctor" && m.IsStatic);
            if (cctor == null)
            {
                cctor = new MethodDefUser(".cctor", MethodSig.CreateStatic(mod.CorLibTypes.Void),
                    MethodImplAttributes.IL, MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName);
                cctor.Body = new CilBody();
                cctor.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
                td.Methods.Add(cctor);
            }
            if (cctor.HasBody && cctor.Body.Instructions.Count == 1 && cctor.Body.Instructions[0].OpCode == OpCodes.Ret)
            {
                var hsCtorRef = new MemberRefUser(mod, ".ctor", MethodSig.CreateInstance(mod.CorLibTypes.Void), new TypeSpecUser(hsSig));
                var body = new CilBody();
                body.Instructions.Add(OpCodes.Newobj.ToInstruction(hsCtorRef));
                body.Instructions.Add(OpCodes.Stsfld.ToInstruction(instancesField));
                body.Instructions.Add(OpCodes.Ret.ToInstruction());
                cctor.Body = body;
                changed = true;
            }
        }

        return changed;
    }

    private static bool PatchCinemachineVirtualCamera(TypeDef td, ModuleDefMD mod)
    {
        bool changed = false;
        var pairs = new[]
        {
            (Field: td.FindField("m_Follow"), Getter: "get_Follow", Setter: "set_Follow"),
            (Field: td.FindField("m_LookAt"), Getter: "get_LookAt", Setter: "set_LookAt"),
        };

        foreach (var (field, getterName, setterName) in pairs)
        {
            if (field == null)
                continue;

            var getter = td.Methods.FirstOrDefault(m =>
                !m.IsStatic && m.Name == getterName && (m.MethodSig?.Params.Count ?? 0) == 0);
            if (getter != null)
            {
                var body = new CilBody();
                body.Instructions.Add(OpCodes.Ldarg_0.ToInstruction());
                body.Instructions.Add(OpCodes.Ldfld.ToInstruction(field));
                body.Instructions.Add(OpCodes.Ret.ToInstruction());
                getter.Body = body;
                changed = true;
            }

            var setter = td.Methods.FirstOrDefault(m =>
                !m.IsStatic && m.Name == setterName && (m.MethodSig?.Params.Count ?? 0) == 1);
            if (setter != null)
            {
                var body = new CilBody();
                body.Instructions.Add(OpCodes.Ldarg_0.ToInstruction());
                body.Instructions.Add(OpCodes.Ldarg_1.ToInstruction());
                body.Instructions.Add(OpCodes.Stfld.ToInstruction(field));
                body.Instructions.Add(OpCodes.Ret.ToInstruction());
                setter.Body = body;
                changed = true;
            }
        }

        return changed;
    }

    private static bool PatchLazyStaticSingletonGetter(TypeDef td, string methodName, string cacheFieldName, ModuleDefMD mod)
    {
        var m = td.Methods.FirstOrDefault(x => x.IsStatic && x.Name == methodName && (x.MethodSig?.Params.Count ?? 0) == 0);
        if (m == null) return false;

        var getTypeFromHandleMi = typeof(Type).GetMethod(nameof(Type.GetTypeFromHandle), new[] { typeof(RuntimeTypeHandle) });
        var getUninitMi = typeof(RuntimeHelpers).GetMethod(nameof(RuntimeHelpers.GetUninitializedObject), new[] { typeof(Type) });
        if (getTypeFromHandleMi == null || getUninitMi == null)
            return false;

        var cacheField = td.FindField(cacheFieldName);
        if (cacheField == null)
        {
            cacheField = new FieldDefUser(cacheFieldName, new FieldSig(m.ReturnType), FieldAttributes.Private | FieldAttributes.Static);
            td.Fields.Add(cacheField);
        }

        var retTypeRef = m.ReturnType.ToTypeDefOrRef();
        var body = new CilBody();
        var il = body.Instructions;
        var done = OpCodes.Ret.ToInstruction();

        il.Add(OpCodes.Ldsfld.ToInstruction(cacheField));
        il.Add(OpCodes.Dup.ToInstruction());
        il.Add(OpCodes.Brtrue_S.ToInstruction(done));
        il.Add(OpCodes.Pop.ToInstruction());
        il.Add(OpCodes.Ldtoken.ToInstruction(retTypeRef));
        il.Add(OpCodes.Call.ToInstruction(mod.Import(getTypeFromHandleMi)));
        il.Add(OpCodes.Call.ToInstruction(mod.Import(getUninitMi)));
        il.Add(OpCodes.Castclass.ToInstruction(retTypeRef));
        il.Add(OpCodes.Dup.ToInstruction());
        il.Add(OpCodes.Stsfld.ToInstruction(cacheField));
        il.Add(done);
        m.Body = body;
        return true;
    }

    private static bool PatchLazyInstanceGetter(TypeDef td, string methodName, string cacheFieldName, ModuleDefMD mod)
    {
        var m = td.Methods.FirstOrDefault(x => !x.IsStatic && x.Name == methodName && (x.MethodSig?.Params.Count ?? 0) == 0);
        if (m == null) return false;

        var getTypeFromHandleMi = typeof(Type).GetMethod(nameof(Type.GetTypeFromHandle), new[] { typeof(RuntimeTypeHandle) });
        var getUninitMi = typeof(RuntimeHelpers).GetMethod(nameof(RuntimeHelpers.GetUninitializedObject), new[] { typeof(Type) });
        if (getTypeFromHandleMi == null || getUninitMi == null)
            return false;

        var cacheField = td.FindField(cacheFieldName);
        if (cacheField == null)
        {
            cacheField = new FieldDefUser(cacheFieldName, new FieldSig(m.ReturnType), FieldAttributes.Private);
            td.Fields.Add(cacheField);
        }

        var retTypeRef = m.ReturnType.ToTypeDefOrRef();
        var loc = new Local(m.ReturnType);
        var body = new CilBody { InitLocals = true };
        body.Variables.Add(loc);
        var il = body.Instructions;
        var done = OpCodes.Ldloc_S.ToInstruction(loc);

        il.Add(OpCodes.Ldarg_0.ToInstruction());
        il.Add(OpCodes.Ldfld.ToInstruction(cacheField));
        il.Add(OpCodes.Stloc_S.ToInstruction(loc));
        il.Add(OpCodes.Ldloc_S.ToInstruction(loc));
        il.Add(OpCodes.Brtrue_S.ToInstruction(done));
        il.Add(OpCodes.Ldtoken.ToInstruction(retTypeRef));
        il.Add(OpCodes.Call.ToInstruction(mod.Import(getTypeFromHandleMi)));
        il.Add(OpCodes.Call.ToInstruction(mod.Import(getUninitMi)));
        il.Add(OpCodes.Castclass.ToInstruction(retTypeRef));
        il.Add(OpCodes.Stloc_S.ToInstruction(loc));
        il.Add(OpCodes.Ldarg_0.ToInstruction());
        il.Add(OpCodes.Ldloc_S.ToInstruction(loc));
        il.Add(OpCodes.Stfld.ToInstruction(cacheField));
        il.Add(done);
        il.Add(OpCodes.Ret.ToInstruction());
        m.Body = body;
        return true;
    }

    private static bool PatchDOTweenModule(ModuleDefMD mod)
    {
        var getTypeFromHandleMi = typeof(Type).GetMethod(nameof(Type.GetTypeFromHandle), new[] { typeof(RuntimeTypeHandle) });
        var getUninitMi = typeof(RuntimeHelpers).GetMethod(nameof(RuntimeHelpers.GetUninitializedObject), new[] { typeof(Type) });
        if (getTypeFromHandleMi == null || getUninitMi == null)
            return false;

        ITypeDefOrRef tcDef;
        ITypeDefOrRef noOptsDef;
        if (mod.Assembly?.Name == "DOTween")
        {
            tcDef = mod.Find("DG.Tweening.Core.TweenerCore`3", false);
            noOptsDef = mod.Find("DG.Tweening.Plugins.Options.NoOptions", false);
        }
        else
        {
            var dotweenRef = mod.GetAssemblyRefs().FirstOrDefault(a => a.Name == "DOTween");
            if (dotweenRef == null)
                return false;
            tcDef = new TypeRefUser(mod, "DG.Tweening.Core", "TweenerCore`3", dotweenRef);
            noOptsDef = new TypeRefUser(mod, "DG.Tweening.Plugins.Options", "NoOptions", dotweenRef);
        }

        if (tcDef == null || noOptsDef == null)
            return false;

        var concreteTweenerSpec = new TypeSpecUser(new GenericInstSig(
            new ClassSig(tcDef),
            mod.CorLibTypes.Int32,
            mod.CorLibTypes.Int32,
            new ValueTypeSig(noOptsDef)));

        var getTypeFromHandle = mod.Import(getTypeFromHandleMi);
        var getUninit = mod.Import(getUninitMi);
        var sigComparer = new SigComparer();
        bool changed = false;

        static bool IsTweenType(TypeSig sig)
        {
            if (sig == null) return false;
            if (sig.FullName is "DG.Tweening.Sequence" or "DG.Tweening.Tweener" or "DG.Tweening.Tween")
                return true;
            return sig is GenericInstSig gi && gi.GenericType?.FullName == "DG.Tweening.Core.TweenerCore`3";
        }

        foreach (var td in mod.GetTypes())
        {
            if (td.IsInterface)
                continue;

            foreach (var m in td.Methods)
            {
                if (!m.HasBody || m.IsAbstract || m.IsRuntime || m.IsConstructor || m.MethodSig == null)
                    continue;

                // Instance fluent methods on Tween/Tweener/Sequence/TweenerCore<,,>.
                if (!m.IsStatic)
                {
                    if (m.ReturnType.FullName is "DG.Tweening.Tween" or "DG.Tweening.Tweener" or "DG.Tweening.Sequence" &&
                        (td.FullName == m.ReturnType.FullName ||
                         m.ReturnType.FullName == "DG.Tweening.Tween" ||
                         (m.ReturnType.FullName == "DG.Tweening.Tweener" && td.FullName == "DG.Tweening.Core.TweenerCore`3")))
                    {
                        var body = new CilBody();
                        body.Instructions.Add(OpCodes.Ldarg_0.ToInstruction());
                        body.Instructions.Add(OpCodes.Ret.ToInstruction());
                        m.Body = body;
                        changed = true;
                    }
                    continue;
                }

                // Static generic fluent methods (e.g., TweenSettingsExtensions.SetEase<T>(T t, ...) where T : Tween).
                if (m.MethodSig.Params.Count >= 1 &&
                    m.ReturnType is GenericMVar rmv && rmv.Number == 0 &&
                    m.MethodSig.Params[0] is GenericMVar pmv && pmv.Number == 0 &&
                    m.GenericParameters.Count >= 1 &&
                    m.GenericParameters[0].GenericParamConstraints.Any(c => c.Constraint?.FullName is "DG.Tweening.Tween" or "DG.Tweening.Tweener" or "DG.Tweening.Sequence"))
                {
                    var body = new CilBody();
                    body.Instructions.Add(OpCodes.Ldarg_0.ToInstruction());
                    body.Instructions.Add(OpCodes.Ret.ToInstruction());
                    m.Body = body;
                    changed = true;
                    continue;
                }

                // Static non-generic fluent methods (e.g., Append(Sequence, Tween), Insert(Sequence, float, Tween), SetOptions(TweenerCore<...>, ...)).
                if (m.MethodSig.Params.Count >= 1 && IsTweenType(m.ReturnType) && sigComparer.Equals(m.ReturnType, m.MethodSig.Params[0]))
                {
                    var body = new CilBody();
                    body.Instructions.Add(OpCodes.Ldarg_0.ToInstruction());
                    body.Instructions.Add(OpCodes.Ret.ToInstruction());
                    m.Body = body;
                    changed = true;
                    continue;
                }

                // Static factory methods returning Tween/Tweener/Sequence/TweenerCore<,,>.
                if (IsTweenType(m.ReturnType))
                {
                    var body = new CilBody { InitLocals = true };
                    EmitInitOutParams(m, body);
                    var il = body.Instructions;
                    var retTypeRef = m.ReturnType.ToTypeDefOrRef();
                    var allocType = m.ReturnType.FullName is "DG.Tweening.Tweener" or "DG.Tweening.Tween"
                        ? concreteTweenerSpec
                        : retTypeRef;
                    il.Add(OpCodes.Ldtoken.ToInstruction(allocType));
                    il.Add(OpCodes.Call.ToInstruction(getTypeFromHandle));
                    il.Add(OpCodes.Call.ToInstruction(getUninit));
                    il.Add(OpCodes.Castclass.ToInstruction(retTypeRef));
                    il.Add(OpCodes.Ret.ToInstruction());
                    m.Body = body;
                    changed = true;
                }
            }
        }

        return changed;
    }

    private static void EmitInitOutParams(MethodDef m, CilBody body)
    {
        var il = body.Instructions;
        for (int i = 0; i < m.Parameters.Count; i++)
        {
            var p = m.Parameters[i];
            if (p.IsHiddenThisParameter) continue;
            if (p.Type is ByRefSig br && p.ParamDef != null && p.ParamDef.IsOut)
            {
                il.Add(Instruction.Create(OpCodes.Ldarg, p));
                var elem = br.Next;
                if (elem.IsValueType || elem.ElementType == ElementType.Var || elem.ElementType == ElementType.MVar)
                    il.Add(OpCodes.Initobj.ToInstruction(elem.ToTypeDefOrRef()));
                else
                {
                    il.Add(OpCodes.Ldnull.ToInstruction());
                    il.Add(OpCodes.Stind_Ref.ToInstruction());
                }
            }
        }
    }

    private static void EmitDefaultStubBody(MethodDef m)
    {
        var body = new CilBody { InitLocals = true };
        m.Body = body;
        var il = body.Instructions;

        EmitInitOutParams(m, body);

        var ret = m.ReturnType;
        switch (ret.ElementType)
        {
            case ElementType.Void:
                break;
            case ElementType.Boolean:
            case ElementType.Char:
            case ElementType.I1:
            case ElementType.U1:
            case ElementType.I2:
            case ElementType.U2:
            case ElementType.I4:
            case ElementType.U4:
                il.Add(OpCodes.Ldc_I4_0.ToInstruction());
                break;
            case ElementType.I8:
            case ElementType.U8:
                il.Add(OpCodes.Ldc_I4_0.ToInstruction());
                il.Add(OpCodes.Conv_I8.ToInstruction());
                break;
            case ElementType.R4:
                il.Add(OpCodes.Ldc_R4.ToInstruction(0f));
                break;
            case ElementType.R8:
                il.Add(OpCodes.Ldc_R8.ToInstruction(0.0));
                break;
            case ElementType.I:
            case ElementType.U:
                il.Add(OpCodes.Ldc_I4_0.ToInstruction());
                il.Add(OpCodes.Conv_I.ToInstruction());
                break;
            case ElementType.ValueType:
            case ElementType.Var:
            case ElementType.MVar:
            case ElementType.GenericInst when ret.IsValueType:
                var loc = new Local(ret);
                body.Variables.Add(loc);
                il.Add(OpCodes.Ldloca_S.ToInstruction(loc));
                il.Add(OpCodes.Initobj.ToInstruction(ret.ToTypeDefOrRef()));
                il.Add(OpCodes.Ldloc_S.ToInstruction(loc));
                break;
            default:
                il.Add(OpCodes.Ldnull.ToInstruction());
                break;
        }
        il.Add(OpCodes.Ret.ToInstruction());
    }

    private static bool EnsureEmptyVoidMethod(TypeDef td, string name, ModuleDefMD mod)
        => EnsureDefaultMethod(td, name, mod.CorLibTypes.Void, mod);

    private static bool EnsureDefaultMethod(TypeDef td, string name, TypeSig retType, ModuleDefMD mod, params TypeSig[] paramTypes)
    {
        int expectedParams = 1 + (paramTypes?.Length ?? 0);
        if (td.Methods.Any(m => m.Name == name && m.Parameters.Count == expectedParams && !m.IsStatic))
            return false;
        var sig = MethodSig.CreateInstance(retType, paramTypes ?? Array.Empty<TypeSig>());
        var m = new MethodDefUser(name, sig, MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig | MethodAttributes.NewSlot);
        m.Body = new CilBody();
        if (retType.ElementType == ElementType.R8)
            m.Body.Instructions.Add(OpCodes.Ldc_R8.ToInstruction(0.0));
        else if (retType.ElementType == ElementType.I4)
            m.Body.Instructions.Add(OpCodes.Ldc_I4_0.ToInstruction());
        else if (retType.ElementType != ElementType.Void)
            m.Body.Instructions.Add(OpCodes.Ldnull.ToInstruction());
        m.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
        td.Methods.Add(m);
        return true;
    }

    private static IMethod FindDefaultBaseCtor(TypeDef td, ModuleDefMD mod)
    {
        if (td.BaseType is TypeDef btd)
            return btd.FindDefaultConstructor();
        if (td.BaseType is TypeRef btr)
        {
            if (btr.FullName == "System.Object")
                return new MemberRefUser(mod, ".ctor", MethodSig.CreateInstance(mod.CorLibTypes.Void), btr);
            var resolved = btr.Resolve();
            var bc = resolved?.FindDefaultConstructor();
            if (bc != null)
                return mod.Import(bc);
        }
        return null;
    }
}
