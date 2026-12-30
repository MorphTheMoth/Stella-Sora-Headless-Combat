using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace ShimAuditor;

[JsonConverter(typeof(StringEnumConverter))]
public enum AssemblyTier
{
    Tier0Bcl,
    Tier1Nuget,
    Tier2Shim,
    Tier3Dummy,
    Unknown
}

[JsonConverter(typeof(StringEnumConverter))]
public enum MemberStatus
{
    Tier0Bcl,
    Tier1Nuget,
    HandImpl,
    HandTrivial,
    AutoStub,
    ShadowingAutoStub,
    UnstrippedInternalCall,
    InterfaceOnly,
    Tier3Patched,
    Tier3StrippedICall,
    Tier3UnstrippedICall,
    Tier3DummyStub,
    Missing
}

[JsonConverter(typeof(StringEnumConverter))]
public enum RiskLevel
{
    Critical,
    High,
    Medium,
    Low,
    Ok
}

public sealed class AuditReport
{
    public string SchemaVersion { get; set; } = "1.0";
    public DateTimeOffset GeneratedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public string ShimDir { get; set; } = "";
    public string DummyDllDir { get; set; } = "";
    public string AllowlistPath { get; set; } = "";
    public HotfixMetadata Hotfix { get; set; } = new();
    public Scorecard Scorecard { get; set; } = new();
    public List<AssemblySummary> Assemblies { get; set; } = new();
    public List<MemberCatalogEntry> Members { get; set; } = new();
    public List<FieldIssue> FieldIssues { get; set; } = new();
    public List<TypeInheritanceIssue> TypeInheritanceIssues { get; set; } = new();
    public List<CharacterKitReadiness> CharacterRoster { get; set; } = new();
    public AssetBundleAuditReport AssetBundles { get; set; } = new();
    public DataAndContractReport ContractsAndData { get; set; } = new();
    public DiffReport Diff { get; set; }
    public BaselineDelta Baseline { get; set; }

    // Reference lists used for --diff comparisons.
    public List<string> AssemblyRefNames { get; set; } = new();
    public List<string> TypeRefKeys { get; set; } = new();
    public List<string> DirectMemberRefKeys { get; set; } = new();
}

public sealed class HotfixMetadata
{
    public string SourcePath { get; set; } = "";
    public long SizeBytes { get; set; }
    public string Md5 { get; set; } = "";
    public int AssemblyRefCount { get; set; }
    public int TypeRefCount { get; set; }
    public int DirectMemberRefCount { get; set; }
    public int TotalMemberRefCount { get; set; }
    public int TypeDefCount { get; set; }
    public int MethodDefCount { get; set; }
    public int UniqueMethodBodyCount { get; set; }
    public int BfsVisitedMethodCount { get; set; }
    public int BfsVisitedTypeCount { get; set; }
    public List<string> DynamicTypeLookupSites { get; set; } = new();
    public List<string> DynamicScriptSeeds { get; set; } = new();
}

public sealed class Scorecard
{
    public int TotalExternalCallsCataloged { get; set; }
    public int CombatReachableCalls { get; set; }
    public int FullDllOnlyCalls { get; set; }
    public int CriticalCount { get; set; }
    public int HighCount { get; set; }
    public int MediumCount { get; set; }
    public int LowCount { get; set; }
    public int OkCount { get; set; }
    public int CombatUnstrippedICalls { get; set; }
    public int CombatShadowingAutoStubs { get; set; }
    public int CombatMissingMembers { get; set; }
    public int CombatAutoStubsNonAllowlisted { get; set; }
    public int CombatTier3NonAllowlisted { get; set; }
    public int Tier2TotalInternalCalls { get; set; }
    public int Tier2CalledInternalCallsFullDll { get; set; }
    public int TrueSyncCombatAutoStubs { get; set; }
    public int FieldIssueCount { get; set; }
    public int TypeInheritanceIssueCount { get; set; }
    public int CharacterCount { get; set; }
    public int CharactersReady { get; set; }
    public int CharactersWithKitBlockers { get; set; }
    public int ContractFailures { get; set; }
    public int WeaverOkCount { get; set; }
    public int WeaverFailCount { get; set; }
    public int EnumDiffCount { get; set; }
    public int DataTableMissingOrBad { get; set; }
    public int AssetBundleFieldSchemaGaps { get; set; }
    public int AssetBundleSiblingGaps { get; set; }
    public int AssetBundleDroppedGameplayClasses { get; set; }
    public int AssetBundleUnresolvedScripts { get; set; }
    public int AssetBundleTypeTreeMismatches { get; set; }
}

public sealed class AssemblySummary
{
    public string Name { get; set; } = "";
    public AssemblyTier Tier { get; set; }
    public int TypeRefCount { get; set; }
    public int DirectMemberRefCount { get; set; }
    public int CombatCallCount { get; set; }
    public int FullDllOnlyCallCount { get; set; }
    public int HandImpl { get; set; }
    public int HandTrivial { get; set; }
    public int AutoStub { get; set; }
    public int ShadowingAutoStub { get; set; }
    public int UnstrippedICall { get; set; }
    public int InterfaceOnly { get; set; }
    public int Tier3Patched { get; set; }
    public int Tier3StrippedICall { get; set; }
    public int Tier3UnstrippedICall { get; set; }
    public int Tier3DummyStub { get; set; }
    public int Missing { get; set; }
    public int Critical { get; set; }
    public int High { get; set; }
    public int Medium { get; set; }
    public int Low { get; set; }
    public int Ok { get; set; }
}

public sealed class MemberCatalogEntry
{
    public string Assembly { get; set; } = "";
    public AssemblyTier Tier { get; set; }
    public string TypeFullName { get; set; } = "";
    public string MemberName { get; set; } = "";
    public string SignatureKey { get; set; } = "";
    public string ReturnType { get; set; } = "";
    public string ResolvedIn { get; set; } = "";
    public MemberStatus Status { get; set; }
    public RiskLevel Risk { get; set; }
    public bool IsCombatReachable { get; set; }
    public bool ReturnValueUsed { get; set; }
    public bool HasCallbackParam { get; set; }
    public bool IsAllowlisted { get; set; }
    public string AllowlistCategory { get; set; }
    public string AllowlistReason { get; set; }
    public string ShadowedBaseMember { get; set; }
    public string InterfaceImplSummary { get; set; }
    public int CombatCallerCount { get; set; }
    public int AllCallerCount { get; set; }
    public List<string> SampleCombatCallers { get; set; } = new();
    public List<string> SampleAllCallers { get; set; } = new();
}

public sealed class FieldIssue
{
    public string Assembly { get; set; } = "";
    public string TypeFullName { get; set; } = "";
    public string FieldName { get; set; } = "";
    public string FieldType { get; set; } = "";
    public bool IsCombatReachable { get; set; }
    public List<string> SampleCallers { get; set; } = new();
}

public sealed class TypeInheritanceIssue
{
    public string HotfixType { get; set; } = "";
    public string Kind { get; set; } = ""; // BaseType or Interface
    public string TargetAssembly { get; set; } = "";
    public string TargetType { get; set; } = "";
    public string Issue { get; set; } = "";
}

public sealed class CharacterKitReadiness
{
    public int CharId { get; set; }
    public int ScriptTypeCount { get; set; }
    public int DirectExternalCallCount { get; set; }
    public bool HasBaseBundle { get; set; }
    public bool HasCombosBundle { get; set; }
    public bool HasConfigsBundle { get; set; }
    public bool HasWeaponsBundle { get; set; }
    public bool HasAnimationsBundle { get; set; }
    public string Status { get; set; } = "READY"; // READY / BLOCKED / MISSING_BUNDLE
    public List<string> BlockingCalls { get; set; } = new();
    public List<string> AllowlistedCalls { get; set; } = new();
    public List<string> MissingBundles { get; set; } = new();
}

public sealed class AssetBundleAuditReport
{
    public bool LiveScanExecuted { get; set; }
    public string BundleScope { get; set; } = "combat";
    public int RoutingRuleCount { get; set; }
    public int IndexedBundleCount { get; set; }
    public int ScannedBundleCount { get; set; }
    public double ScanElapsedSeconds { get; set; }
    public List<string> ScanErrors { get; set; } = new();
    public List<StaticFieldSchemaGap> StaticFieldSchemaGaps { get; set; } = new();
    public List<AssetClassCount> SupportedClassCounts { get; set; } = new();
    public List<AssetClassCount> DroppedGameplayClasses { get; set; } = new();
    public List<AssetClassCount> DroppedArtClasses { get; set; } = new();
    public List<ScriptResolutionEntry> UnresolvedScripts { get; set; } = new();
    public int ResolvedScriptCount { get; set; }
    public int IgnoredScriptCount { get; set; }
    public List<SiblingBundleGap> SiblingBundleGaps { get; set; } = new();
    public List<TypeTreeFieldMismatch> TypeTreeMismatches { get; set; } = new();
}

public sealed class StaticFieldSchemaGap
{
    public string FieldType { get; set; } = "";
    public string Category { get; set; } = "";
    public string Detail { get; set; } = "";
    public int FieldCount { get; set; }
    public List<string> SampleFields { get; set; } = new();
}

public sealed class AssetClassCount
{
    public string ClassName { get; set; } = "";
    public int ClassId { get; set; }
    public int Count { get; set; }
    public List<string> SampleBundles { get; set; } = new();
}

public sealed class ScriptResolutionEntry
{
    public string ScriptFullName { get; set; } = "";
    public int Count { get; set; }
    public List<string> SampleBundles { get; set; } = new();
}

public sealed class SiblingBundleGap
{
    public string SourcePattern { get; set; } = "";
    public string TargetSuffix { get; set; } = "";
    public bool MissingOnDisk { get; set; }
    public int OccurrenceCount { get; set; }
    public List<string> SamplePairs { get; set; } = new();
}

public sealed class TypeTreeFieldMismatch
{
    public string ClrType { get; set; } = "";
    public string FieldName { get; set; } = "";
    public string TreeFieldType { get; set; } = "";
    public string Kind { get; set; } = ""; // MissingOnClr / NameMismatch / UnhandledTreeType
    public int OccurrenceCount { get; set; }
    public List<string> SampleBundles { get; set; } = new();
}

public sealed class DataAndContractReport
{
    public List<WeaverCheckResult> Weavers { get; set; } = new();
    public List<HostContractResult> HostContracts { get; set; } = new();
    public List<EnumDiffEntry> EnumDiffs { get; set; } = new();
    public List<string> UnmappedCharAttributeFields { get; set; } = new();
    public bool DataArcxChecked { get; set; }
    public string DataArcxPath { get; set; } = "";
    public int DataArcxEntryCount { get; set; }
    public int HotfixBinTableRefCount { get; set; }
    public List<DataTableCheckResult> DataTables { get; set; } = new();
}

public sealed class WeaverCheckResult
{
    public string Name { get; set; } = "";
    public bool Passed { get; set; }
    public string Error { get; set; }
    public List<string> WovenHooks { get; set; } = new();
    public List<string> SkippedOptional { get; set; } = new();
}

public sealed class HostContractResult
{
    public string Owner { get; set; } = "";
    public string TargetType { get; set; } = "";
    public string Member { get; set; } = "";
    public string Kind { get; set; } = ""; // Type / Method / Field / Property / FieldOrProperty
    public bool Passed { get; set; }
    public string Detail { get; set; } = "";
}

public sealed class EnumDiffEntry
{
    public string HotfixEnumName { get; set; } = "";
    public string HostEnumName { get; set; } = "";
    public string Name { get; set; } = "";
    public string Kind { get; set; } = ""; // MissingInHost / MissingInHotfix / ValueMismatch
    public string HotfixValue { get; set; }
    public string HostValue { get; set; }
}

public sealed class DataTableCheckResult
{
    public string TablePath { get; set; } = "";
    public bool Exists { get; set; }
    public bool ValidHeader { get; set; }
    public string Version { get; set; } = "";
    public int RowCount { get; set; }
    public string Error { get; set; }
}

public sealed class DiffReport
{
    public string OldHotfixPath { get; set; } = "";
    public string NewHotfixPath { get; set; } = "";
    public string OldMd5 { get; set; } = "";
    public string NewMd5 { get; set; } = "";
    public int TypeDefDelta { get; set; }
    public int MethodBodyDelta { get; set; }
    public List<string> AddedAssemblyRefs { get; set; } = new();
    public List<string> RemovedAssemblyRefs { get; set; } = new();
    public List<string> AddedTypeRefs { get; set; } = new();
    public List<string> RemovedTypeRefs { get; set; } = new();
    public List<string> AddedDirectMemberRefs { get; set; } = new();
    public List<string> RemovedDirectMemberRefs { get; set; } = new();
    public List<string> NewBlockingCalls { get; set; } = new();
    public List<string> AddedCharacters { get; set; } = new();
    public List<CharacterDiffEntry> CharacterStatuses { get; set; } = new();
    public List<string> ContractRegressions { get; set; } = new();
    public List<string> NewEnumDiffs { get; set; } = new();
    public List<string> NewUnmappedCharAttributes { get; set; } = new();
}

public sealed class CharacterDiffEntry
{
    public int CharId { get; set; }
    public string Status { get; set; } = "";
    public List<string> BlockingCalls { get; set; } = new();
}

public sealed class BaselineDelta
{
    public string BaselinePath { get; set; } = "";
    public string BaselineGeneratedAt { get; set; } = "";
    public int CriticalDelta { get; set; }
    public int HighDelta { get; set; }
    public int MediumDelta { get; set; }
    public int LowDelta { get; set; }
    public int OkDelta { get; set; }
    public List<string> NewlyFixed { get; set; } = new();
    public List<string> NewlyBlocked { get; set; } = new();
    public List<string> StatusChanged { get; set; } = new();
}
