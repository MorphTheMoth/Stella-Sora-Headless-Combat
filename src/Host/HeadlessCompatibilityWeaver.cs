using System;
using System.IO;
using System.Linq;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using dnlib.DotNet.Writer;

namespace StellaSoraHeadless.Host;

/// <summary>Removes presentation-only calls that prevent combat initialization in a headless scene.</summary>
public static class HeadlessCompatibilityWeaver
{
    public static byte[] Weave(byte[] hotfixBytes)
    {
        using var module = ModuleDefMD.Load(hotfixBytes);
        module.EnableTypeDefFindCache = true;
        Apply(module);
        using var output = new MemoryStream();
        module.Write(output, new ModuleWriterOptions(module) { MetadataLogger = DummyLogger.NoThrowInstance });
        return output.ToArray();
    }

    internal static void Apply(ModuleDefMD module)
    {
        var type = module.GetTypes().SingleOrDefault(t => t.FullName == "AdventureModuleController");
        var enter = type?.Methods.SingleOrDefault(m => m.Name == "OnEnter" && m.MethodSig != null &&
            !m.IsStatic && m.MethodSig.RetType.ElementType == ElementType.Void &&
            m.MethodSig.Params.Count == 1 && m.MethodSig.Params[0].FullName == "System.Action");
        if (enter?.Body == null)
            throw new InvalidOperationException("Headless compatibility: AdventureModuleController.OnEnter(Action) was not found.");

        var cameraCalls = enter.Body.Instructions.Where(i =>
            (i.OpCode.Code == Code.Call || i.OpCode.Code == Code.Callvirt) &&
            i.Operand is IMethod method && method.DeclaringType?.FullName == "AdventurePlayerController" &&
            method.Name == "SetupCameraStack" && method.MethodSig != null && method.MethodSig.HasThis &&
            method.MethodSig.Params.Count == 0 && method.MethodSig.RetType.ElementType == ElementType.Void).ToArray();
        if (cameraCalls.Length != 1)
            throw new InvalidOperationException($"Headless compatibility: expected one SetupCameraStack call in OnEnter, found {cameraCalls.Length}.");

        var indicatorCalls = enter.Body.Instructions.Where(i =>
            (i.OpCode.Code == Code.Call || i.OpCode.Code == Code.Callvirt) &&
            i.Operand is IMethod method && method.DeclaringType?.FullName == "AdventureIndicatorController" &&
            method.Name == "Setup" && method.MethodSig != null && method.MethodSig.HasThis &&
            method.MethodSig.Params.Count == 1 && method.MethodSig.Params[0].FullName == "HotfixEnum/worldLevelType" &&
            method.MethodSig.RetType.ElementType == ElementType.Void).ToArray();
        if (indicatorCalls.Length != 1)
            throw new InvalidOperationException($"Headless compatibility: expected one indicator Setup call in OnEnter, found {indicatorCalls.Length}.");

        enter.Body.SimplifyBranches();

        // Consume the player controller already on the stack, then let the game's
        // remaining initialization run, including combat suppression config.
        cameraCalls[0].OpCode = OpCodes.Pop;
        cameraCalls[0].Operand = null;

        // The indicator setup configures camera outlines and blob visuals. It has
        // both a receiver and an argument on the stack.
        var indicatorCall = indicatorCalls[0];
        int indicatorIndex = enter.Body.Instructions.IndexOf(indicatorCall);
        indicatorCall.OpCode = OpCodes.Pop;
        indicatorCall.Operand = null;
        enter.Body.Instructions.Insert(indicatorIndex + 1, OpCodes.Pop.ToInstruction());

        // Witch time and ultimate sequences toggle a closeup camera. Their
        // gameplay timing is handled elsewhere; only these rendering operations
        // need to be skipped when no camera stack exists.
        var playerController = module.GetTypes().SingleOrDefault(t => t.FullName == "AdventurePlayerController");
        foreach (var (name, count) in new[] { ("EnableCloseupCamera", 6), ("DisableCloseupCamera", 1) })
        {
            var cameraMethod = playerController?.Methods.SingleOrDefault(m => m.Name == name && !m.IsStatic &&
                m.MethodSig?.Params.Count == count && m.MethodSig.RetType.ElementType == ElementType.Void);
            if (cameraMethod?.Body == null) continue;
            cameraMethod.Body = new CilBody();
            cameraMethod.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
        }

        // Monster rendering setup dereferences graphics components that do not
        // exist headlessly. Its base call creates the visual-control component
        // used by other actor code; keep that call and skip the renderer setup.
        var monster = module.GetTypes().SingleOrDefault(t => t.FullName == "MonsterAdventureActor");
        if (monster != null)
        {
            var setup = monster.Methods.SingleOrDefault(m => m.Name == "SetupVisualComponents" && !m.IsStatic &&
                m.MethodSig?.Params.Count == 2 && m.MethodSig.Params.All(p => p.ElementType == ElementType.R4) &&
                m.MethodSig.RetType.ElementType == ElementType.Void);
            var baseCalls = setup?.Body?.Instructions.Where(i => i.OpCode.Code == Code.Call &&
                i.Operand is IMethod method && method.DeclaringType?.FullName == "AdventureActor" &&
                method.Name == "SetupVisualComponents").ToArray();
            if (baseCalls == null || baseCalls.Length != 1)
                throw new InvalidOperationException("Headless compatibility: expected the monster visual setup base call.");
            var baseSetup = (IMethod)baseCalls[0].Operand;
            setup.Body = new CilBody();
            setup.Body.Instructions.Add(OpCodes.Ldarg_0.ToInstruction());
            setup.Body.Instructions.Add(OpCodes.Ldarg_1.ToInstruction());
            setup.Body.Instructions.Add(OpCodes.Ldarg_2.ToInstruction());
            setup.Body.Instructions.Add(OpCodes.Call.ToInstruction(baseSetup));
            setup.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
        }

        // Custom camera handlers dereference Cinemachine cameras and MainCamera
        // clip planes that do not exist headlessly.
        var customCam = module.GetTypes().SingleOrDefault(t => t.FullName == "AdventureCustomCameraControlHandler");
        if (customCam != null)
        {
            foreach (string name in new[] { "Awake", "Start", "LateUpdate", "Active", "DeActive" })
            {
                var method = customCam.Methods.SingleOrDefault(m => m.Name == name && !m.IsStatic &&
                    m.MethodSig?.Params.Count == 0 && m.MethodSig.RetType.ElementType == ElementType.Void);
                if (method?.Body == null) continue;
                method.Body = new CilBody();
                method.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
            }
        }

        // Minimap Awake reads cullingMasks from presentation cameras while
        // SceneSingleton<AdventureMiniMapController>.Awake registers the singleton.
        var miniMap = module.GetTypes().SingleOrDefault(t => t.FullName == "AdventureMiniMapController");
        if (miniMap != null)
        {
            var awake = miniMap.Methods.SingleOrDefault(m => m.Name == "Awake" && !m.IsStatic &&
                m.MethodSig?.Params.Count == 0 && m.MethodSig.RetType.ElementType == ElementType.Void);
            var baseAwakeCall = awake?.Body?.Instructions.FirstOrDefault(i => i.OpCode.Code == Code.Call &&
                i.Operand is IMethod method && method.Name == "Awake" &&
                method.DeclaringType?.FullName != "AdventureMiniMapController");
            if (awake?.Body != null && baseAwakeCall?.Operand is IMethod baseAwake)
            {
                awake.Body = new CilBody();
                awake.Body.Instructions.Add(OpCodes.Ldarg_0.ToInstruction());
                awake.Body.Instructions.Add(OpCodes.Call.ToInstruction(baseAwake));
                awake.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
            }
        }

        // Material FX playback mutates shaders/materials and overdraw queues;
        // OnBind/Stop/Release continue running against the headless shims.
        var matFx = module.GetTypes().SingleOrDefault(t => t.FullName == "AdventureFXPlayer_Material");
        if (matFx != null)
        {
            var playInternal = matFx.Methods.SingleOrDefault(m => m.Name == "Play_Internal" && !m.IsStatic &&
                m.MethodSig?.Params.Count == 0 && m.MethodSig.RetType.ElementType == ElementType.Void);
            if (playInternal?.Body != null)
            {
                playInternal.Body = new CilBody();
                playInternal.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
            }
        }
    }
}
