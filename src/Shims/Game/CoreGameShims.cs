using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using TrueSync;
using UnityEngine;

public interface IModuleController { }

public class StandaloneLockStepManager : LockStepManager
{
    protected float _lastUpdateLocalTime;
    protected float _localTime;

    private void Awake()
    {
        if (Instance != null)
            Debug.LogError("StandaloneLockStepManager more than one!");
        Instance = this;
        fixedDeltaTime = FP.FromFloat(Time.fixedDeltaTime);
    }

    private void OnDestroy()
    {
        if (ReferenceEquals(Instance, this))
            Instance = null;
    }

    protected override void OnPause() => Time.timeScale = 0f;
    protected override void OnResume() => OnTimeScaleChanged();

    protected override void OnTimeScaleChanged()
    {
        if (!paused)
            Time.timeScale = (_globalTimeScale * _globalPerformTimeScale * _globalTimeScaleMultiplier).AsFloat();
    }

    public override void Reset()
    {
        base.Reset();
        _lastUpdateLocalTime = 0f;
        _localTime = 0f;
    }

    public void LogicFixedUpdate()
    {
        frameCount++;
        FP gScale = _globalTimeScale * _globalPerformTimeScale * _globalTimeScaleMultiplier;
        unscaledDeltaTime = TSMath.Max(FP.Zero, fixedDeltaTime * gScale);
        unscaledTime += unscaledDeltaTime;
        deltaTime = TSMath.Max(FP.Zero, unscaledDeltaTime * logicTimeScale);
        time += deltaTime;
        onUpdate?.Invoke();
    }
}

public abstract class ModuleController<T> : MonoBehaviour, IModuleController where T : ModuleController<T>
{
    public static T Instance { get; protected set; }

    protected virtual void Awake()
    {
        Instance = this as T;
        if (GameController.Instance != null)
            GameController.Instance.currentModuleController = this;
    }

    protected virtual void OnDestroy()
    {
        if (ReferenceEquals(Instance, this))
            Instance = null;
    }

    public virtual void OnEnter(Action flowCallback) => flowCallback?.Invoke();
    public virtual void OnExit(Action flowCallback) => flowCallback?.Invoke();
    public virtual void OnBeforeExit() { }
    public virtual void OnAfterEnter() { }
    public virtual void OnExitGame() { }
}

public interface IBehaviourState<T>
{
    void SetFSM(BehaviourFSM<T> fsm);
    int GetStateID();
    void SetAI(string aiPath);
    void OnEnter(IBehaviourState<T> preState, Action onComplete = null, Action onLeave = null);
    void OnReset(Action onComplete = null, Action onLeave = null);
    void OnUpdate();
    void OnLeave(IBehaviourState<T> nextState);
}

public class BehaviourFSM<T>
{
    protected T _owner;
    protected SortedDictionary<int, IBehaviourState<T>> _dicOfState = new();
    protected IBehaviourState<T> _curState;
    protected IBehaviourState<T> _preState;

    public event Action<IBehaviourState<T>, IBehaviourState<T>> onSwitchState;

    public T owner => _owner;

    public BehaviourFSM(T owner) { _owner = owner; }

    public int GetCurStateID() => _curState != null ? _curState.GetStateID() : 0;
    public int GetPreStateID() => _preState != null ? _preState.GetStateID() : 0;

    public virtual bool RegistState(IBehaviourState<T> state, string aiPath = "")
    {
        if (state == null || _dicOfState.ContainsKey(state.GetStateID()))
            return false;
        _dicOfState[state.GetStateID()] = state;
        state.SetFSM(this);
        if (!string.IsNullOrEmpty(aiPath))
            state.SetAI(aiPath);
        return true;
    }

    public virtual bool SwitchState(int iNewStateID, Action onComplete = null, Action onLeave = null)
    {
        if (_curState != null && _curState.GetStateID() == iNewStateID)
        {
            _curState.OnReset(onComplete, onLeave);
            return true;
        }
        if (!_dicOfState.TryGetValue(iNewStateID, out var newState))
            return false;
        _preState = _curState;
        _preState?.OnLeave(newState);
        onSwitchState?.Invoke(_preState, newState);
        _curState = newState;
        _curState.OnEnter(_preState, onComplete, onLeave);
        return true;
    }

    public virtual void OnUpdate() => _curState?.OnUpdate();
}

namespace Nova.Client
{
    public sealed class Config : Google.Protobuf.IMessage<Config>
    {
        public string Key { get; set; } = string.Empty;
        public string Value { get; set; } = string.Empty;

        public static Google.Protobuf.MessageParser<Config> Parser { get; } =
            new Google.Protobuf.MessageParser<Config>(() => new Config());

        public Google.Protobuf.Reflection.MessageDescriptor Descriptor => null;

        public void MergeFrom(Google.Protobuf.CodedInputStream input)
        {
            uint tag;
            while ((tag = input.ReadTag()) != 0)
            {
                switch (tag)
                {
                    case 10: Key = input.ReadString(); break;
                    case 18: Value = input.ReadString(); break;
                    default: input.SkipLastField(); break;
                }
            }
        }

        public void MergeFrom(Config message)
        {
            if (message == null) return;
            if (message.Key.Length != 0) Key = message.Key;
            if (message.Value.Length != 0) Value = message.Value;
        }

        public void WriteTo(Google.Protobuf.CodedOutputStream output)
        {
            if (Key.Length != 0) { output.WriteRawTag(10); output.WriteString(Key); }
            if (Value.Length != 0) { output.WriteRawTag(18); output.WriteString(Value); }
        }

        public int CalculateSize() => 0;
        public Config Clone() => new() { Key = Key, Value = Value };
        public bool Equals(Config other) => other != null && Key == other.Key && Value == other.Value;
    }
}

public class GameDataController : Singleton<GameDataController>
{
    private const int MagicKey = 0x39354;
    private const string BinVersion = "0.1.0.2";

    public static bool binFormatEnabled => true;
    public bool isLQA = true;
    public bool loaded { get; private set; }
    public DataArcxLoader Archive { get; private set; }
    public Dictionary<string, Nova.Client.Config> Config_Map { get; } = new(StringComparer.Ordinal);

    public void OpenArchive(string arcxPath)
    {
        Archive?.Dispose();
        Archive = new DataArcxLoader(arcxPath);
        Config_Map.Clear();
        Action<byte[]> addCfg = data =>
        {
            var cfg = Nova.Client.Config.Parser.ParseFrom(data);
            if (!string.IsNullOrEmpty(cfg.Key))
                Config_Map[cfg.Key] = cfg;
        };
        LoadCommonBinData("bin/Config.bytes", null, (_, data) => addCfg(data), null, addCfg);
        loaded = true;
    }

    public void Load(string languageType) { }
    public void Unload() { Archive?.Dispose(); Archive = null; loaded = false; }

    public Nova.Client.Config GetConfig(string key)
        => key != null && Config_Map.TryGetValue(key, out var c) ? c : null;

    public string LoadTableData(string filepath) => Archive?.ReadTextDecrypted(filepath);
    public string LoadTextData(string filepath) => Archive?.ReadTextDecrypted(filepath);

    public Dictionary<string, string> LoadLanguageJsonTable(string tableName) => null;

    public void LoadCommonBinData(
        string filepath,
        Action<int, byte[]> primaryIntAction,
        Action<string, byte[]> primaryStringAction,
        Action<long, byte[]> primaryLongAction,
        Action<byte[]> noPrimaryAction)
    {
        if (Archive == null)
            throw new InvalidOperationException($"GameDataController.Archive is not initialized when loading {filepath}");

        byte[] buf = Archive.ReadRawDecrypted(filepath);
        if (buf == null)
            throw new System.IO.FileNotFoundException($"Table not found in data.arcx: {filepath}");

        int pos = 0;
        int magic = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(pos, 4)); pos += 4;
        if (magic != MagicKey)
            throw new System.IO.InvalidDataException($"Invalid bin magic 0x{magic:X} in {filepath}");

        short verLen = BinaryPrimitives.ReadInt16LittleEndian(buf.AsSpan(pos, 2)); pos += 2;
        string ver = Encoding.UTF8.GetString(buf, pos, verLen); pos += verLen;
        if (ver != BinVersion)
            throw new System.IO.InvalidDataException($"Unsupported bin version '{ver}' in {filepath}");

        byte hasPk = buf[pos++];
        byte keyType = buf[pos++];
        int rowCount = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(pos, 4)); pos += 4;

        for (int i = 0; i < rowCount; i++)
        {
            int intKey = 0;
            long longKey = 0;
            string strKey = null;

            if (hasPk == 1)
            {
                if (keyType == 1)
                {
                    intKey = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(pos, 4));
                    pos += 4;
                }
                else if (keyType == 2)
                {
                    longKey = BinaryPrimitives.ReadInt64LittleEndian(buf.AsSpan(pos, 8));
                    pos += 8;
                }
                else
                {
                    short klen = BinaryPrimitives.ReadInt16LittleEndian(buf.AsSpan(pos, 2));
                    pos += 2;
                    strKey = Encoding.UTF8.GetString(buf, pos, klen);
                    pos += klen;
                }
            }

            short dataLen = BinaryPrimitives.ReadInt16LittleEndian(buf.AsSpan(pos, 2));
            pos += 2;
            byte[] rowBytes = new byte[dataLen];
            Buffer.BlockCopy(buf, pos, rowBytes, 0, dataLen);
            pos += dataLen;

            if (hasPk != 1)
                noPrimaryAction?.Invoke(rowBytes);
            else if (keyType == 1)
                primaryIntAction?.Invoke(intKey, rowBytes);
            else if (keyType == 2)
                primaryLongAction?.Invoke(longKey, rowBytes);
            else
                primaryStringAction?.Invoke(strKey, rowBytes);
        }
    }
}

public static class StringParamHelper
{
    public static int ParseStringParamToInt(string value)
        => int.Parse(value, CultureInfo.InvariantCulture);

    public static bool TryParseStringParamToInt(string value, out int intValue)
        => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out intValue);

    public static float ParseStringParamToFloat(string value)
        => float.Parse(value, CultureInfo.InvariantCulture);

    public static bool TryParseStringParamToFloat(string value, out float floatValue)
        => float.TryParse(value, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out floatValue);
}

public static class GameMathUtils
{
    public static Vector3 YAxisSkewTransformPointByLine(Vector3 point, Vector3 refLineStartPoint, Vector3 refLineEndPoint, float originLineLength)
    {
        Vector3 d = refLineEndPoint - refLineStartPoint;
        float horizLen = new Vector2(d.x, d.z).magnitude;
        if (horizLen <= Mathf.Epsilon || originLineLength <= Mathf.Epsilon)
            return point;
        float signedAngleDeg = Vector2.Angle(Vector2.up, new Vector2(d.x, d.z)) * (d.x >= 0f ? 1f : -1f);
        float scale = horizLen / originLineLength;
        Vector3 p = new(point.x * scale, point.y, point.z * scale);
        p = Quaternion.Euler(0f, signedAngleDeg, 0f) * p;
        p.y += new Vector2(p.x, p.z).magnitude * (d.y / horizLen);
        return refLineStartPoint + p;
    }
}

public static class GameObjectExtensions
{
    public static T AddOrGetComponent<T>(this GameObject go) where T : Component
    {
        if (go == null) return null;
        return go.GetComponent<T>() ?? go.AddComponent<T>();
    }
}

public class LocalTypeCache
{
    public Type type;
    public MethodInfo initMethod;
    public MethodInfo specialEnableMethod;
    public MethodInfo enableMethod;
    public MethodInfo startMethod;
    public MethodInfo updateMethod;
    public MethodInfo pauseMethod;
    public MethodInfo resumeMethod;
    public MethodInfo stopMethod;
    public MethodInfo disableMethod;
    public MethodInfo specialDisableMethod;
    public MethodInfo LevelStartMethod;
    public MethodInfo LevelEndMethod;
    public MethodInfo LoadLevelControllerMethod;
    public MethodInfo LoadDynamicModuleLevelControllerMethod;
}

public class HybridCLRManager : MonoSingleton<HybridCLRManager>
{
    private static Assembly _hotfixAssembly;
    private readonly Dictionary<string, LocalTypeCache> _typeCaches = new();

    public static void RegisterHotfixAssembly(Assembly asm) => _hotfixAssembly = asm;

    public LocalTypeCache LoadLocalTypes(string typeStr)
    {
        if (string.IsNullOrEmpty(typeStr)) return null;
        if (_typeCaches.TryGetValue(typeStr, out var cached)) return cached;

        var t = _hotfixAssembly?.GetType(typeStr);
        if (t == null)
        {
            NovaLogger.Error($"HybridCLRManager.LoadLocalTypes: type not found: {typeStr}");
            return null;
        }

        const BindingFlags bf = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        var cache = new LocalTypeCache
        {
            type = t,
            initMethod = t.GetMethod("OnInit", bf),
            specialEnableMethod = t.GetMethod("OnSpecialEnable", bf),
            enableMethod = t.GetMethod("OnEnable", bf),
            startMethod = t.GetMethod("OnStart", bf),
            updateMethod = t.GetMethod("OnUpdate", bf),
            pauseMethod = t.GetMethod("OnPause", bf),
            resumeMethod = t.GetMethod("OnResume", bf),
            stopMethod = t.GetMethod("OnStop", bf),
            disableMethod = t.GetMethod("OnDisable", bf),
            specialDisableMethod = t.GetMethod("OnSpecialDisable", bf),
            LevelStartMethod = t.GetMethod("OnLevelStart", bf),
            LevelEndMethod = t.GetMethod("OnLevelEnd", bf),
            LoadLevelControllerMethod = t.GetMethod("LoadLevelController", bf),
            LoadDynamicModuleLevelControllerMethod = t.GetMethod("DynamicModule_LoadLevelController", bf)
        };
        _typeCaches[typeStr] = cache;
        return cache;
    }
}

public class GameController : MonoSingleton<GameController>
{
    public IModuleController currentModuleController;
    public int boxID;
    public object dynamicModuleParams;
    public bool uploadDamageData;
    private TSRandom _rdmForRoguelikeLevel = TSRandom.New(42);

    public string currentModuleName => currentModuleController?.GetType().Name ?? string.Empty;
    public bool entryLevelUIFadeIn { get; set; }
    public object metaData { get; set; }

    public void NewRdmInstance() => _rdmForRoguelikeLevel = TSRandom.New(42);
    public int Random_Roguelike(int min, int max) => min == max ? min : _rdmForRoguelikeLevel.Next(min, max);
    public FP Random_Roguelike(FP min, FP max) => min == max ? min : _rdmForRoguelikeLevel.Next(min, max);
    public FP Random_Roguelike(float min, float max) => _rdmForRoguelikeLevel.Next((FP)min, (FP)max);
    public void ClearMapStageCount() { }
    public void ClearMetaData() => metaData = null;
    public void ClearSeed() { }
    public void SaveMsg(string msg) { }
}

public class UIGameSystemSetup : Singleton<UIGameSystemSetup>
{
    public enum TimeLinePlayType { everyTime = 0, dayThree = 1, dayOnce = 2, none = 3 }
    public bool EnableAttackGizmos => false;
    public bool EnableMouseInputDir => false;
    public TimeLinePlayType PlayType { get; set; } = TimeLinePlayType.none;
}

public static class AdventureGlobalState
{
    public static bool IsStarTowerPrologue;
    public static bool ManualFXInitialize;
}

public static class AdventureStateProxy
{
    public static bool IsLoadingLevel { get; set; }
    public static int LastPanelId { get; set; }
}

public interface IAdventurePlayerRuntime { }
public interface IAdventureIndicatorRuntime { }

public static class AdventureRuntime
{
    public static IAdventurePlayerRuntime Player { get; set; }
    public static IAdventureIndicatorRuntime Indicator { get; set; }
}

public static class PlayerContext
{
    public static long PlayerUid { get; set; }
}

public class LuaManager : MonoSingleton<LuaManager>
{
    public static Action<string, object[]> OnEventFired;

    public void FireEvent(string eventName) => OnEventFired?.Invoke(eventName, Array.Empty<object>());
    public void FireEvent<T1>(string eventName, T1 a1) => OnEventFired?.Invoke(eventName, new object[] { a1 });
    public void FireEvent<T1, T2>(string eventName, T1 a1, T2 a2) => OnEventFired?.Invoke(eventName, new object[] { a1, a2 });
    public void FireEvent<T1, T2, T3>(string eventName, T1 a1, T2 a2, T3 a3) => OnEventFired?.Invoke(eventName, new object[] { a1, a2, a3 });
    public void FireEntityEvent(string eventName, long entityId) { }
}
