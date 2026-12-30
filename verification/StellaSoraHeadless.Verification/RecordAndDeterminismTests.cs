using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using StellaSoraHeadless.Host;
using TrueSync;
using Xunit;

namespace StellaSoraHeadless.Verification;

[Collection("HotfixRuntime")]
public sealed class RecordAndDeterminismTests
{
    [Fact]
    public void ForcedSeedOverridesNewAndInitAndRestoresCleanly()
    {
        var previous = TSRandom.ForcedSeed;
        try
        {
            TSRandom.ForcedSeed = 42;
            var a = TSRandom.New(111);
            var b = TSRandom.New(999);
            Assert.Equal(a.Next(), b.Next());
            Assert.Equal(a.Next(), b.Next());

            TSRandom.Init();
            int fromInit = TSRandom.instance.Next();
            var expected = TSRandom.New(123).Next();
            Assert.Equal(expected, fromInit);
        }
        finally
        {
            TSRandom.ForcedSeed = previous;
        }
    }

    [Fact]
    public void RecordScalesFlatAndPercentEmblemsCorrectlyAndKeepsBuildRankOnly()
    {
        var paths = HeadlessPaths.FromDefaults();
        if (!GameDataController.Instance.loaded)
            GameDataController.Instance.OpenArchive(paths.DataArcxPath);
        var ctx = HotfixLoadContext.Load(paths);

        string nebula = """
            build 127 125 107 214070 214048 214019 214071 214041 214040 510707:6 510708:6 512701:6 512501:6 512502:6 90016:20 90017:20
            c 127 lv90 a8 s10 t5 f30
            c 125 lv90 a8 s10 t5 f30
            c 107 lv90 a8 s10 t5 f30
            emblem 127 1 2704 402 601 101
            """;

        var computed = BuildImporter.ComputeBuild(BuildImporter.ParseNebulaCommands(nebula), ctx.HotfixAssembly);
        var record = JObject.Parse(BuildImporter.BuildRecordJson(computed));

        var char127 = record["chars"]!.Single(c => (int)c["charId"]! == 127);
        var char125 = record["chars"]!.Single(c => (int)c["charId"]! == 125);

        // Record.chars[].build holds StarTowerBuildRank attrs only; emblems live in gems[].
        Assert.True(JToken.DeepEquals(char127["build"], char125["build"]),
            $"Expected char 127 build {char127["build"]} to match char 125 build {char125["build"]}.");

        var attrs = (JArray)char127["gems"]![0]!["attrs"]!;
        var pctAttr = attrs.Single(a => (int)a[0]! == 2704);
        var flatAttr = attrs.Single(a => (int)a[0]! == 101);
        Assert.Equal(3000.0, (double)pctAttr[1]!);
        Assert.Equal(0.3, (double)pctAttr[2]!);
        // Live-game logs emit CfgValue = Value * 10000 for both percent and flat emblem attrs.
        Assert.Equal(6800000.0, (double)flatAttr[1]!);
        Assert.Equal(680.0, (double)flatAttr[2]!);

        // Actual applied Hp on RawAttrs still adds only the flat 680 (not 6,800,000).
        var cs127 = computed.Characters.Single(c => c.CharId == 127);
        Assert.Equal(cs127.BaseAttrs["Hp"] + cs127.DiscAttrs.GetValueOrDefault("Hp") + cs127.BuildAttrs.GetValueOrDefault("Hp") + 680L, cs127.Get("Hp"));

        // Live-game Record JSON uses uppercase shorthand keys (NORMALDMG, not NormalDmgRatio).
        Assert.NotNull(char127["base"]!["NORMALDMG"]);
        Assert.Null(char127["base"]!["NormalDmgRatio"]);
        Assert.NotNull(record["pct"]!["NORMALDMG"]);

        // Talent table lookup must not collide with TalentGroup; t5 activates all 5 fate key nodes.
        Assert.Equal(5, cs127.TalentKeyNodes.Count);
        Assert.All(cs127.TalentKeyNodes, Assert.True);
        Assert.Contains(computed.Phase2Effects, e => e.CharId == 127 && e.Source.StartsWith("talent:"));
    }

    [Fact]
    public void AnimationSlotConfigComponentResolvesSlotsFallbackAndVariantGroups()
    {
        var root = new UnityEngine.GameObject("Actor");
        var customRoot = new UnityEngine.GameObject("RootSlot").transform;
        var body = new UnityEngine.GameObject("BodySlot").transform;
        var altBody = new UnityEngine.GameObject("AltBodySlot").transform;
        var cfg = root.AddComponent<AnimationSlotConfigComponent>();
        cfg.rootSlot = customRoot;
        cfg.bodySlot = body;
        cfg.variantGroups = new[]
        {
            new AnimationSlotConfigComponent.AnimationSlotConfigVariantGroup
            {
                name = "alt",
                bodySlot = altBody
            }
        };

        Assert.Same(root.transform, cfg.GetSlotNode(AnimationSlotConfigComponent.SlotType.Base));
        Assert.Same(customRoot, cfg.GetSlotNode(AnimationSlotConfigComponent.SlotType.Root));
        Assert.Same(body, cfg.GetSlotNode(AnimationSlotConfigComponent.SlotType.Body));
        Assert.Null(cfg.GetSlotNode(AnimationSlotConfigComponent.SlotType.Head, fallbackToRoot: false));
        Assert.Same(customRoot, cfg.GetSlotNode(AnimationSlotConfigComponent.SlotType.Head, fallbackToRoot: true));

        Assert.True(cfg.ActiveVariantSlotGroup("alt"));
        Assert.Same(altBody, cfg.GetSlotNode(AnimationSlotConfigComponent.SlotType.Body));
        cfg.ActiveDefaultSlotGroup();
        Assert.Same(body, cfg.GetSlotNode(AnimationSlotConfigComponent.SlotType.Body));
    }

    [Fact]
    public void FromCombatLogInfersPerCharTalentTierFromBuffAndEffectEvents()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"talent_infer_{System.Guid.NewGuid():N}.txt");
        try
        {
            File.WriteAllLines(tmp, new[]
            {
                """{"Type":"Record","team":[107,160,113],"chars":[{"charId":107,"level":90,"advance":8},{"charId":160,"level":90,"advance":8},{"charId":113,"level":90,"advance":8}]}""",
                """{"Type":"Buff","Action":"Add","ConfigId":10790500}""",
                """{"Type":"Buff","Action":"Add","ConfigId":11396311}""",
                """{"Type":"Buff","Action":"Add","ConfigId":16094011}"""
            });
            var cfg = BuildImporter.FromCombatLog(tmp);
            Assert.Equal(5, cfg.Team.Single(c => c.Id == 107).Talent);
            Assert.Equal(0, cfg.Team.Single(c => c.Id == 160).Talent);
            Assert.Equal(3, cfg.Team.Single(c => c.Id == 113).Talent);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public void AnimationClipAndSimpleAnimationSampleTransformHierarchyOverTime()
    {
        var root = new UnityEngine.GameObject("Root");
        var rot = new UnityEngine.GameObject("Rotation");
        var pos = new UnityEngine.GameObject("Position");
        rot.transform.SetParent(root.transform, false);
        pos.transform.SetParent(rot.transform, false);

        var clip = new UnityEngine.AnimationClip { name = "Sweep", length = 1.0f };
        uint posHash = unchecked((uint)UnityEngine.Animator.StringToHash("Rotation/Position"));
        uint rotHash = unchecked((uint)UnityEngine.Animator.StringToHash("Rotation"));
        // StreamedClip: curve 0..2 = Position (z: 1 -> 11 over 1s), curve 3..5 = Rotation Euler (y: 0 -> -90 over 1s).
        clip.SetTransformCurveData(
            new[]
            {
                new UnityEngine.TransformCurveBinding(posHash, 1, 0),
                new UnityEngine.TransformCurveBinding(rotHash, 4, 3),
            },
            new[]
            {
                new UnityEngine.StreamedClipFrame(0f, new[]
                {
                    new UnityEngine.StreamedCurveKey(0, 0, 0, 0, 0f),
                    new UnityEngine.StreamedCurveKey(1, 0, 0, 0, 0f),
                    new UnityEngine.StreamedCurveKey(2, 0, 0, 10f, 1f),
                    new UnityEngine.StreamedCurveKey(3, 0, 0, 0, 0f),
                    new UnityEngine.StreamedCurveKey(4, 0, 0, -90f, 0f),
                    new UnityEngine.StreamedCurveKey(5, 0, 0, 0f, 0f),
                })
            },
            streamedCurveCount: 6,
            denseClip: null,
            constantData: null);

        var sa = root.AddComponent<SimpleAnimation>();
        sa.AddClip(clip, "Default");
        Assert.True(sa.Play("Default"));
        Assert.InRange(pos.transform.localPosition.z, 0.99f, 1.01f);

        UnityEngine.Time.deltaTime = 0.5f;
        UnityEngine.MonoBehaviour.RunUpdatePhase();
        // At t = 0.5: localPosition.z = 6, localEulerAngles.y = -45 deg -> world x = -6*sin(45 deg) = -4.2426, z = 6*cos(45 deg) = 4.2426.
        Assert.InRange(pos.transform.localPosition.z, 5.99f, 6.01f);
        Assert.InRange(pos.transform.position.x, -4.25f, -4.23f);
        Assert.InRange(pos.transform.position.z, 4.23f, 4.25f);
    }

    [Fact]
    public void Perk22FxPrefabHydratesHighCrc32PathHashAndSamplesRotation()
    {
        var paths = HeadlessPaths.FromDefaults();
        using var hydrator = new AssetBundleHydrator(paths);
        if (hydrator.ResolveBundleFilePath("char_16001_fx.unity3d") == null)
            return;

        var prefab = hydrator.LoadAssetFromBundle("char_16001_fx.unity3d", "fx_16001_base_Skill_Sup_Perk22_Slot", typeof(UnityEngine.GameObject)) as UnityEngine.GameObject;
        Assert.NotNull(prefab);

        var simpleAnim = prefab.GetComponentInChildren<SimpleAnimation>();
        Assert.NotNull(simpleAnim);
        simpleAnim.Initialize();

        var state = simpleAnim.GetState("Default");
        Assert.NotNull(state);
        Assert.NotNull(state.clip);
        Assert.True(state.clip.length > 1.0f, $"Expected Perk22 clip length > 1.0s, got {state.clip.length}");

        var slot = prefab.transform.FindInChildren("Slot");
        Assert.NotNull(slot);
        var rotation = prefab.transform.FindInChildren("Rotation");
        Assert.NotNull(rotation);

        var instance = UnityEngine.Object.Instantiate(prefab);
        var instAnim = instance.GetComponentInChildren<SimpleAnimation>();
        var instSlot = instance.transform.FindInChildren("Slot");
        var instRot = instance.transform.FindInChildren("Rotation");

        instAnim.Play("Default");
        var pos0 = instSlot.position;
        var rot0 = instRot.localRotation;

        UnityEngine.Time.deltaTime = 0.7f;
        UnityEngine.MonoBehaviour.RunUpdatePhase();
        var posMid = instSlot.position;
        var rotMid = instRot.localRotation;

        UnityEngine.Time.deltaTime = 0.7f;
        UnityEngine.MonoBehaviour.RunUpdatePhase();
        var posEnd = instSlot.position;

        Assert.True(UnityEngine.Vector3.Distance(pos0, posMid) > 1.0f, $"Expected Slot to move between t=0 and t=0.7s, got {pos0} -> {posMid}");
        Assert.True(UnityEngine.Vector3.Distance(posMid, posEnd) > 1.0f, $"Expected Slot to move between t=0.7s and t=1.4s, got {posMid} -> {posEnd}");
        Assert.True(UnityEngine.Quaternion.Dot(rot0, rotMid) < 0.99f || UnityEngine.Vector3.Distance(pos0, posMid) > 5.0f,
            $"Expected Rotation to spin over time, got {rot0.eulerAngles} -> {rotMid.eulerAngles}");
    }
}
