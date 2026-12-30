using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace ShimAuditor;

public static class ReportWriter
{
    public static void WriteJson(AuditReport report, string path)
    {
        EnsureParentDir(path);
        var settings = new JsonSerializerSettings
        {
            Formatting = Formatting.Indented,
            NullValueHandling = NullValueHandling.Ignore
        };
        settings.Converters.Add(new StringEnumConverter());
        File.WriteAllText(path, JsonConvert.SerializeObject(report, settings));
    }

    public static void WriteMarkdown(AuditReport report, string path)
    {
        EnsureParentDir(path);
        var sb = new StringBuilder(64 * 1024);
        var sc = report.Scorecard;
        var hf = report.Hotfix;

        sb.AppendLine("# StellaSoraHeadless — Shim & Hydration Audit Map");
        sb.AppendLine();
        sb.AppendLine($"- **Generated (UTC):** `{report.GeneratedAtUtc:yyyy-MM-dd HH:mm:ss}Z`");
        sb.AppendLine($"- **Hotfix:** `{hf.SourcePath}` (`{hf.SizeBytes:N0}` B, md5 `{hf.Md5}`)");
        sb.AppendLine($"- **Metadata:** `{hf.AssemblyRefCount}` AssemblyRefs, `{hf.TypeRefCount}` TypeRefs, `{hf.DirectMemberRefCount}` direct MemberRefs (`{hf.TotalMemberRefCount}` total), `{hf.TypeDefCount:N0}` TypeDefs, `{hf.MethodDefCount:N0}` MethodDefs (`{hf.UniqueMethodBodyCount:N0}` unique bodies)");
        sb.AppendLine($"- **Combat BFS coverage:** `{hf.BfsVisitedMethodCount:N0}` methods across `{hf.BfsVisitedTypeCount:N0}` types");
        sb.AppendLine($"- **Shim dir:** `{report.ShimDir}` | **DummyDll dir:** `{report.DummyDllDir}`");
        sb.AppendLine($"- **Allowlist:** `{report.AllowlistPath}`");
        sb.AppendLine();

        // 1. Executive Scorecard
        sb.AppendLine("## 1. Executive Scorecard");
        sb.AppendLine();
        sb.AppendLine("| Metric | Value |");
        sb.AppendLine("| --- | ---: |");
        sb.AppendLine($"| Total external calls cataloged (full DLL) | {sc.TotalExternalCallsCataloged:N0} |");
        sb.AppendLine($"| Combat-reachable external calls | {sc.CombatReachableCalls:N0} |");
        sb.AppendLine($"| Full-DLL-only external calls | {sc.FullDllOnlyCalls:N0} |");
        sb.AppendLine($"| **P0 Critical** | **{sc.CriticalCount}** |");
        sb.AppendLine($"| **P1 High** | **{sc.HighCount}** |");
        sb.AppendLine($"| **P2 Medium** | **{sc.MediumCount}** |");
        sb.AppendLine($"| Low (allowlisted / non-combat) | {sc.LowCount} |");
        sb.AppendLine($"| Ok (implemented / BCL / NuGet / patched) | {sc.OkCount} |");
        sb.AppendLine($"| Combat unstripped InternalCalls / PInvokes | {sc.CombatUnstrippedICalls} |");
        sb.AppendLine($"| Combat ShadowingAutoStubs (ShimCompleter masking base impl) | {sc.CombatShadowingAutoStubs} |");
        sb.AppendLine($"| Combat Missing members | {sc.CombatMissingMembers} |");
        sb.AppendLine($"| Combat AutoStubs (non-allowlisted) | {sc.CombatAutoStubsNonAllowlisted} |");
        sb.AppendLine($"| Combat Tier-3 DummyDll calls (non-allowlisted) | {sc.CombatTier3NonAllowlisted} |");
        sb.AppendLine($"| Tier-2 total InternalCalls / PInvokes (called in full DLL) | {sc.Tier2TotalInternalCalls:N0} ({sc.Tier2CalledInternalCallsFullDll}) |");
        sb.AppendLine($"| `TrueSync` combat AutoStubs / ICalls / Missing | {sc.TrueSyncCombatAutoStubs} |");
        sb.AppendLine($"| External field issues / AOT inheritance issues | {sc.FieldIssueCount} / {sc.TypeInheritanceIssueCount} |");
        sb.AppendLine($"| Characters (`READY` / `BLOCKED` / total) | {sc.CharactersReady} / {sc.CharactersWithKitBlockers} / {sc.CharacterCount} |");
        sb.AppendLine($"| Weavers (`OK` / `FAIL`) | {sc.WeaverOkCount} / {sc.WeaverFailCount} |");
        sb.AppendLine($"| Host reflection contract failures | {sc.ContractFailures} |");
        sb.AppendLine($"| Enum alignment diffs | {sc.EnumDiffCount} |");
        sb.AppendLine($"| `data.arcx` missing/bad tables | {sc.DataTableMissingOrBad} |");
        sb.AppendLine($"| AssetBundle static schema entries | {sc.AssetBundleFieldSchemaGaps} |");
        sb.AppendLine($"| AssetBundle sibling-bundle gaps / dropped gameplay classes / unresolved scripts / TypeTree mismatches | {sc.AssetBundleSiblingGaps} / {sc.AssetBundleDroppedGameplayClasses} / {sc.AssetBundleUnresolvedScripts} / {sc.AssetBundleTypeTreeMismatches} |");
        sb.AppendLine();

        // 2. Actionable Priority Queue
        sb.AppendLine("## 2. Actionable Priority Queue");
        sb.AppendLine();
        AppendRiskTable(sb, "### P0 — Critical (Crash Bombs, Shadowing Stubs, Missing Members)",
            report.Members.Where(m => m.Risk == RiskLevel.Critical).ToList());
        AppendRiskTable(sb, "### P1 — High (Non-Allowlisted Combat Stubs With Used Return Value or Callback)",
            report.Members.Where(m => m.Risk == RiskLevel.High).ToList());
        AppendRiskTable(sb, "### P2 — Medium (Non-Allowlisted Void Combat Stubs / Trivial Returns)",
            report.Members.Where(m => m.Risk == RiskLevel.Medium).ToList());

        if (report.FieldIssues.Count > 0)
        {
            sb.AppendLine("### Field Reference Issues");
            sb.AppendLine();
            sb.AppendLine("| Combat? | Assembly | Type | Field | FieldType | Sample Callers |");
            sb.AppendLine("| --- | --- | --- | --- | --- | --- |");
            foreach (var f in report.FieldIssues.Take(100))
                sb.AppendLine($"| {(f.IsCombatReachable ? "Yes" : "No")} | `{Esc(f.Assembly)}` | `{Esc(f.TypeFullName)}` | `{Esc(f.FieldName)}` | `{Esc(f.FieldType)}` | {Esc(string.Join(", ", f.SampleCallers.Take(3)))} |");
            sb.AppendLine();
        }

        if (report.TypeInheritanceIssues.Count > 0)
        {
            sb.AppendLine("### AOT Type Inheritance Issues");
            sb.AppendLine();
            sb.AppendLine("| Hotfix Type | Kind | Target Assembly | Target Type | Issue |");
            sb.AppendLine("| --- | --- | --- | --- | --- |");
            foreach (var t in report.TypeInheritanceIssues.Take(100))
                sb.AppendLine($"| `{Esc(t.HotfixType)}` | {t.Kind} | `{Esc(t.TargetAssembly)}` | `{Esc(t.TargetType)}` | {Esc(t.Issue)} |");
            sb.AppendLine();
        }

        // 3. Complete Assembly Map
        sb.AppendLine("## 3. Complete Assembly Map");
        sb.AppendLine();
        sb.AppendLine("| Assembly | Tier | TypeRefs | Direct MRs | Combat Calls | Full-Only | HandImpl | Trivial | AutoStub | Shadow | ICall | T3Patched | T3StripIC | T3UnstrIC | T3Dummy | Missing | P0 | P1 | P2 |");
        sb.AppendLine("| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");
        foreach (var a in report.Assemblies)
        {
            sb.AppendLine($"| `{Esc(a.Name)}` | {a.Tier} | {a.TypeRefCount} | {a.DirectMemberRefCount} | {a.CombatCallCount} | {a.FullDllOnlyCallCount} | {a.HandImpl} | {a.HandTrivial} | {a.AutoStub} | {a.ShadowingAutoStub} | {a.UnstrippedICall} | {a.Tier3Patched} | {a.Tier3StrippedICall} | {a.Tier3UnstrippedICall} | {a.Tier3DummyStub} | {a.Missing} | {a.Critical} | {a.High} | {a.Medium} |");
        }
        sb.AppendLine();

        // 4. Full Combat-Reachable Member Catalog (grouped by assembly)
        sb.AppendLine("## 4. Full Combat-Reachable Member Catalog");
        sb.AppendLine();
        sb.AppendLine("Non-implemented / allowlisted / Tier-3 entries are shown expanded; implemented (`HandImpl`, `Tier3Patched`, `Tier0Bcl`, `Tier1Nuget`, `InterfaceOnly`) entries are in collapsible sections so the map stays complete and readable.");
        sb.AppendLine();

        var combatByAsm = report.Members
            .Where(m => m.IsCombatReachable)
            .GroupBy(m => m.Assembly, StringComparer.Ordinal)
            .OrderByDescending(g => g.Count(m => m.Risk is RiskLevel.Critical or RiskLevel.High or RiskLevel.Medium))
            .ThenBy(g => ShimInspector.ClassifyTier(g.Key))
            .ThenBy(g => g.Key, StringComparer.Ordinal);

        foreach (var grp in combatByAsm)
        {
            var items = grp.ToList();
            var unimpl = items.Where(m => m.Status is not (MemberStatus.HandImpl or MemberStatus.Tier3Patched or MemberStatus.Tier0Bcl or MemberStatus.Tier1Nuget or MemberStatus.InterfaceOnly)).ToList();
            var impl = items.Where(m => m.Status is MemberStatus.HandImpl or MemberStatus.Tier3Patched or MemberStatus.Tier0Bcl or MemberStatus.Tier1Nuget or MemberStatus.InterfaceOnly).ToList();

            sb.AppendLine($"### `{Esc(grp.Key)}` ({ShimInspector.ClassifyTier(grp.Key)}) — {items.Count} combat calls ({unimpl.Count} unimplemented/stub/allowlisted, {impl.Count} implemented)");
            sb.AppendLine();

            if (unimpl.Count > 0)
            {
                sb.AppendLine("| Risk | Status | RetUsed/CB | Callers | Signature | Notes / Allowlist | Sample Callers |");
                sb.AppendLine("| --- | --- | --- | ---: | --- | --- | --- |");
                foreach (var m in unimpl.OrderBy(x => x.Risk).ThenByDescending(x => x.CombatCallerCount).ThenBy(x => x.SignatureKey))
                {
                    string flags = $"{(m.ReturnValueUsed ? "RET" : "-")}/{(m.HasCallbackParam ? "CB" : "-")}";
                    string note = m.ShadowedBaseMember != null ? $"Shadows `{m.ShadowedBaseMember}`"
                        : m.IsAllowlisted ? $"Allowlisted ({m.AllowlistCategory})"
                        : m.Status == MemberStatus.Tier3DummyStub ? "Tier-3 silent default"
                        : "";
                    sb.AppendLine($"| **{m.Risk}** | `{m.Status}` | {flags} | {m.CombatCallerCount} | `{Esc(m.SignatureKey)}` | {Esc(note)} | {Esc(string.Join(", ", m.SampleCombatCallers.Take(2)))} |");
                }
                sb.AppendLine();
            }

            if (impl.Count > 0)
            {
                sb.AppendLine($"<details><summary>Implemented / BCL / NuGet / Interface ({impl.Count})</summary>");
                sb.AppendLine();
                sb.AppendLine("| Status | Callers | Signature | Resolved In / Impl |");
                sb.AppendLine("| --- | ---: | --- | --- |");
                foreach (var m in impl.OrderBy(x => x.Status).ThenByDescending(x => x.CombatCallerCount).ThenBy(x => x.SignatureKey))
                {
                    string extra = m.InterfaceImplSummary != null ? $"{m.ResolvedIn} [{m.InterfaceImplSummary}]" : m.ResolvedIn;
                    sb.AppendLine($"| `{m.Status}` | {m.CombatCallerCount} | `{Esc(m.SignatureKey)}` | `{Esc(extra)}` |");
                }
                sb.AppendLine();
                sb.AppendLine("</details>");
                sb.AppendLine();
            }
        }

        // Non-combat unstripped InternalCalls / full-DLL-only summary
        var fullOnlyICalls = report.Members.Where(m => !m.IsCombatReachable && !m.IsAllowlisted && m.Status is MemberStatus.UnstrippedInternalCall or MemberStatus.Tier3UnstrippedICall).ToList();
        if (fullOnlyICalls.Count > 0)
        {
            sb.AppendLine($"<details><summary>Full-DLL-Only Unstripped InternalCalls (outside combat BFS, non-allowlisted): {fullOnlyICalls.Count}</summary>");
            sb.AppendLine();
            sb.AppendLine("| Assembly | Status | Callers | Signature | Sample Callers |");
            sb.AppendLine("| --- | --- | ---: | --- | --- |");
            foreach (var m in fullOnlyICalls.OrderByDescending(x => x.AllCallerCount).Take(200))
                sb.AppendLine($"| `{Esc(m.Assembly)}` | `{m.Status}` | {m.AllCallerCount} | `{Esc(m.SignatureKey)}` | {Esc(string.Join(", ", m.SampleAllCallers.Take(2)))} |");
            sb.AppendLine();
            sb.AppendLine("</details>");
            sb.AppendLine();
        }

        // 5. AssetBundle Hydration Map
        sb.AppendLine("## 5. AssetBundle Hydration Map");
        sb.AppendLine();
        var ab = report.AssetBundles;
        sb.AppendLine($"- **Live scan executed:** `{ab.LiveScanExecuted}` (scope: `{ab.BundleScope}`, routing rules: `{ab.RoutingRuleCount}`, indexed bundles: `{ab.IndexedBundleCount}`, scanned: `{ab.ScannedBundleCount}`, elapsed: `{ab.ScanElapsedSeconds:F2}s`)");
        sb.AppendLine($"- **MonoBehaviours resolved / ignored / unresolved:** `{ab.ResolvedScriptCount:N0}` / `{ab.IgnoredScriptCount:N0}` / `{ab.UnresolvedScripts.Count}`");
        if (ab.ScanErrors.Count > 0)
        {
            sb.AppendLine($"- **Scan errors ({ab.ScanErrors.Count}):** {string.Join("; ", ab.ScanErrors.Take(5).Select(Esc))}");
        }
        sb.AppendLine();

        sb.AppendLine("### Static Combat Serialized Field Schema Gaps");
        sb.AppendLine();
        if (ab.StaticFieldSchemaGaps.Count == 0)
            sb.AppendLine("_None._");
        else
        {
            sb.AppendLine("| Category | Field Type | Count | Detail | Sample Fields |");
            sb.AppendLine("| --- | --- | ---: | --- | --- |");
            foreach (var g in ab.StaticFieldSchemaGaps)
                sb.AppendLine($"| `{g.Category}` | `{Esc(g.FieldType)}` | {g.FieldCount} | {Esc(g.Detail)} | {Esc(string.Join(", ", g.SampleFields.Take(3)))} |");
        }
        sb.AppendLine();

        if (ab.LiveScanExecuted)
        {
            sb.AppendLine("### Sibling-Bundle / External CAB Gaps (not pre-opened by `ComboSiblingSuffixRules`)");
            sb.AppendLine();
            if (ab.SiblingBundleGaps.Count == 0)
                sb.AppendLine("_None._");
            else
            {
                sb.AppendLine("| Source Pattern | Target Suffix | Missing On Disk? | Occurrences | Samples |");
                sb.AppendLine("| --- | --- | --- | ---: | --- |");
                foreach (var g in ab.SiblingBundleGaps)
                    sb.AppendLine($"| `{Esc(g.SourcePattern)}` | `{Esc(g.TargetSuffix)}` | {(g.MissingOnDisk ? "**YES**" : "No")} | {g.OccurrenceCount} | {Esc(string.Join(", ", g.SamplePairs.Take(2)))} |");
            }
            sb.AppendLine();

            sb.AppendLine("### Dropped Non-Art `AssetClassID`s");
            sb.AppendLine();
            if (ab.DroppedGameplayClasses.Count == 0)
                sb.AppendLine("_None._");
            else
            {
                sb.AppendLine("| AssetClassID | ID | Count | Sample Bundles |");
                sb.AppendLine("| --- | ---: | ---: | --- |");
                foreach (var c in ab.DroppedGameplayClasses)
                    sb.AppendLine($"| `{Esc(c.ClassName)}` | {c.ClassId} | {c.Count:N0} | {Esc(string.Join(", ", c.SampleBundles.Take(3)))} |");
            }
            sb.AppendLine();

            sb.AppendLine("### Unresolved Local `MonoBehaviour` Scripts");
            sb.AppendLine();
            if (ab.UnresolvedScripts.Count == 0)
                sb.AppendLine("_None._");
            else
            {
                sb.AppendLine("| Script | Count | Sample Bundles |");
                sb.AppendLine("| --- | ---: | --- |");
                foreach (var u in ab.UnresolvedScripts.Take(100))
                    sb.AppendLine($"| `{Esc(u.ScriptFullName)}` | {u.Count} | {Esc(string.Join(", ", u.SampleBundles.Take(3)))} |");
            }
            sb.AppendLine();

            sb.AppendLine("### TypeTree vs CLR Field Mismatches");
            sb.AppendLine();
            if (ab.TypeTreeMismatches.Count == 0)
                sb.AppendLine("_None._");
            else
            {
                sb.AppendLine("| Kind | CLR Type | Field | Tree Type | Count | Sample Bundles |");
                sb.AppendLine("| --- | --- | --- | --- | ---: | --- |");
                foreach (var m in ab.TypeTreeMismatches.Take(100))
                    sb.AppendLine($"| `{m.Kind}` | `{Esc(m.ClrType)}` | `{Esc(m.FieldName)}` | `{Esc(m.TreeFieldType)}` | {m.OccurrenceCount} | {Esc(string.Join(", ", m.SampleBundles.Take(2)))} |");
            }
            sb.AppendLine();

            sb.AppendLine($"<details><summary>Supported AssetClassIDs ({ab.SupportedClassCounts.Count}) & Dropped Art Classes ({ab.DroppedArtClasses.Count})</summary>");
            sb.AppendLine();
            sb.AppendLine("| Bucket | AssetClassID | ID | Count |");
            sb.AppendLine("| --- | --- | ---: | ---: |");
            foreach (var c in ab.SupportedClassCounts)
                sb.AppendLine($"| Supported | `{Esc(c.ClassName)}` | {c.ClassId} | {c.Count:N0} |");
            foreach (var c in ab.DroppedArtClasses)
                sb.AppendLine($"| Art/Ignored | `{Esc(c.ClassName)}` | {c.ClassId} | {c.Count:N0} |");
            sb.AppendLine();
            sb.AppendLine("</details>");
            sb.AppendLine();
        }

        // 6. Host Contracts, Weavers & data.arcx Parity
        sb.AppendLine("## 6. Host Contracts, Weavers & `data.arcx` Parity");
        sb.AppendLine();
        var cd = report.ContractsAndData;

        sb.AppendLine("### Weavers");
        sb.AppendLine();
        sb.AppendLine("| Weaver | Result | Woven Hooks | Skipped Optional | Error |");
        sb.AppendLine("| --- | --- | ---: | ---: | --- |");
        foreach (var w in cd.Weavers)
            sb.AppendLine($"| `{Esc(w.Name)}` | {(w.Passed ? "OK" : "**FAIL**")} | {w.WovenHooks.Count} | {w.SkippedOptional.Count} | {Esc(w.Error ?? (w.SkippedOptional.Count > 0 ? string.Join(", ", w.SkippedOptional) : ""))} |");
        sb.AppendLine();

        var failedContracts = cd.HostContracts.Where(c => !c.Passed).ToList();
        sb.AppendLine($"### Host Reflection Contracts ({cd.HostContracts.Count - failedContracts.Count}/{cd.HostContracts.Count} passed)");
        sb.AppendLine();
        if (failedContracts.Count > 0)
        {
            sb.AppendLine("| Owner | Target Type | Member | Kind | Detail |");
            sb.AppendLine("| --- | --- | --- | --- | --- |");
            foreach (var c in failedContracts)
                sb.AppendLine($"| `{c.Owner}` | `{Esc(c.TargetType)}` | `{Esc(c.Member)}` | {c.Kind} | {Esc(c.Detail)} |");
            sb.AppendLine();
        }
        sb.AppendLine($"<details><summary>All Host Reflection Contracts ({cd.HostContracts.Count})</summary>");
        sb.AppendLine();
        sb.AppendLine("| Status | Owner | Target Type | Member | Kind | Detail |");
        sb.AppendLine("| --- | --- | --- | --- | --- | --- |");
        foreach (var c in cd.HostContracts)
            sb.AppendLine($"| {(c.Passed ? "OK" : "**FAIL**")} | `{c.Owner}` | `{Esc(c.TargetType)}` | `{Esc(c.Member)}` | {c.Kind} | {Esc(c.Detail)} |");
        sb.AppendLine();
        sb.AppendLine("</details>");
        sb.AppendLine();

        sb.AppendLine($"### Enum & `Lua2CSharpInfo_CharAttribute` Alignment ({cd.EnumDiffs.Count} enum diffs, {cd.UnmappedCharAttributeFields.Count} unmapped attr fields)");
        sb.AppendLine();
        if (cd.EnumDiffs.Count > 0)
        {
            sb.AppendLine("| Hotfix Enum | Host Enum | Member | Kind | Hotfix | Host |");
            sb.AppendLine("| --- | --- | --- | --- | --- | --- |");
            foreach (var e in cd.EnumDiffs)
                sb.AppendLine($"| `{Esc(e.HotfixEnumName)}` | `{Esc(e.HostEnumName)}` | `{Esc(e.Name)}` | `{e.Kind}` | `{e.HotfixValue ?? "-"}` | `{e.HostValue ?? "-"}` |");
            sb.AppendLine();
        }
        if (cd.UnmappedCharAttributeFields.Count > 0)
        {
            sb.AppendLine($"**Unmapped `Lua2CSharpInfo_CharAttribute` numeric fields:** {string.Join(", ", cd.UnmappedCharAttributeFields.Select(x => $"`{Esc(x)}`"))}");
            sb.AppendLine();
        }

        if (cd.DataArcxChecked)
        {
            var badTables = cd.DataTables.Where(t => !t.Exists || !t.ValidHeader).ToList();
            sb.AppendLine($"### `data.arcx` Table Integrity (`{cd.DataTables.Count - badTables.Count}/{cd.DataTables.Count}` OK, `{cd.DataArcxEntryCount:N0}` archive entries, `{cd.HotfixBinTableRefCount}` `bin/*.bytes` literals in `HotfixDataController`)");
            sb.AppendLine();
            if (badTables.Count > 0)
            {
                sb.AppendLine("| Table | Exists | Header OK | Version | Error |");
                sb.AppendLine("| --- | --- | --- | --- | --- |");
                foreach (var t in badTables)
                    sb.AppendLine($"| `{Esc(t.TablePath)}` | {t.Exists} | {t.ValidHeader} | `{Esc(t.Version)}` | {Esc(t.Error)} |");
                sb.AppendLine();
            }
        }

        // 7. Character Roster Readiness Matrix
        sb.AppendLine("## 7. Character Roster Readiness Matrix");
        sb.AppendLine();
        sb.AppendLine("| Char ID | Status | Scripts | Direct Ext Calls | Base | Combos | Configs | Weapons | Anims | Blockers / Missing |");
        sb.AppendLine("| ---: | --- | ---: | ---: | --- | --- | --- | --- | --- | --- |");
        foreach (var c in report.CharacterRoster)
        {
            static string Flag(bool b) => b ? "Y" : "-";
            string notes = c.BlockingCalls.Count > 0
                ? string.Join("; ", c.BlockingCalls.Take(3))
                : c.MissingBundles.Count > 0 ? "Missing: " + string.Join(", ", c.MissingBundles) : "";
            sb.AppendLine($"| {c.CharId} | `{c.Status}` | {c.ScriptTypeCount} | {c.DirectExternalCallCount} | {Flag(c.HasBaseBundle)} | {Flag(c.HasCombosBundle)} | {Flag(c.HasConfigsBundle)} | {Flag(c.HasWeaponsBundle)} | {Flag(c.HasAnimationsBundle)} | {Esc(notes)} |");
        }
        sb.AppendLine();

        // 8. Diff / Baseline
        if (report.Diff != null)
        {
            var d = report.Diff;
            sb.AppendLine("## 8. Hotfix Update Diff");
            sb.AppendLine();
            sb.AppendLine($"- **Old:** `{d.OldHotfixPath}` (md5 `{d.OldMd5}`)");
            sb.AppendLine($"- **New:** `{d.NewHotfixPath}` (md5 `{d.NewMd5}`)");
            sb.AppendLine($"- **TypeDefs delta:** `{d.TypeDefDelta:+0;-0;0}` | **Unique method bodies delta:** `{d.MethodBodyDelta:+0;-0;0}`");
            sb.AppendLine($"- **AssemblyRefs:** `+{d.AddedAssemblyRefs.Count}` / `-{d.RemovedAssemblyRefs.Count}`");
            sb.AppendLine($"- **TypeRefs:** `+{d.AddedTypeRefs.Count}` / `-{d.RemovedTypeRefs.Count}`");
            sb.AppendLine($"- **Direct MemberRefs:** `+{d.AddedDirectMemberRefs.Count}` / `-{d.RemovedDirectMemberRefs.Count}`");
            sb.AppendLine($"- **New blocking calls:** `{d.NewBlockingCalls.Count}` | **Contract regressions:** `{d.ContractRegressions.Count}` | **New enum diffs:** `{d.NewEnumDiffs.Count}`");
            sb.AppendLine();

            AppendList(sb, "### Added AssemblyRefs", d.AddedAssemblyRefs, 50);
            AppendList(sb, "### Removed AssemblyRefs", d.RemovedAssemblyRefs, 50);
            AppendList(sb, "### Added TypeRefs", d.AddedTypeRefs, 100);
            AppendList(sb, "### Removed TypeRefs", d.RemovedTypeRefs, 100);
            AppendList(sb, "### Added Direct MemberRefs", d.AddedDirectMemberRefs, 150);
            AppendList(sb, "### Removed Direct MemberRefs", d.RemovedDirectMemberRefs, 100);
            AppendList(sb, "### Newly Introduced Blocking Calls", d.NewBlockingCalls, 100);
            AppendList(sb, "### Host Contract Regressions", d.ContractRegressions, 100);
            AppendList(sb, "### New Enum Diffs", d.NewEnumDiffs, 100);
            AppendList(sb, "### New Unmapped `Lua2CSharpInfo_CharAttribute` Fields", d.NewUnmappedCharAttributes, 100);

            if (d.CharacterStatuses.Count > 0)
            {
                sb.AppendLine($"### Newly Added Characters ({d.CharacterStatuses.Count})");
                sb.AppendLine();
                sb.AppendLine("| Char ID | Status | Blocking Calls |");
                sb.AppendLine("| ---: | --- | --- |");
                foreach (var cs in d.CharacterStatuses)
                    sb.AppendLine($"| {cs.CharId} | `{cs.Status}` | {Esc(string.Join("; ", cs.BlockingCalls.Take(4)))} |");
                sb.AppendLine();
            }
        }

        if (report.Baseline != null)
        {
            var b = report.Baseline;
            sb.AppendLine("## 8b. Baseline Delta");
            sb.AppendLine();
            sb.AppendLine($"- **Baseline:** `{b.BaselinePath}` (`{b.BaselineGeneratedAt}`)");
            sb.AppendLine($"- **Deltas:** P0 `{b.CriticalDelta:+0;-0;0}`, P1 `{b.HighDelta:+0;-0;0}`, P2 `{b.MediumDelta:+0;-0;0}`, Low `{b.LowDelta:+0;-0;0}`, Ok `{b.OkDelta:+0;-0;0}`");
            sb.AppendLine($"- **Newly fixed:** `{b.NewlyFixed.Count}` | **Newly blocked:** `{b.NewlyBlocked.Count}` | **Other status changes:** `{b.StatusChanged.Count}`");
            sb.AppendLine();
            AppendList(sb, "### Newly Fixed", b.NewlyFixed, 100);
            AppendList(sb, "### Newly Blocked", b.NewlyBlocked, 100);
            AppendList(sb, "### Other Status Changes", b.StatusChanged, 100);
        }

        // Dynamic lookup sites
        if (hf.DynamicTypeLookupSites.Count > 0)
        {
            sb.AppendLine("<details><summary>Dynamic Type Lookup Sites in Hotfix</summary>");
            sb.AppendLine();
            foreach (var s in hf.DynamicTypeLookupSites)
                sb.AppendLine($"- `{Esc(s)}`");
            sb.AppendLine();
            sb.AppendLine("</details>");
            sb.AppendLine();
        }

        File.WriteAllText(path, sb.ToString());
    }

    public static void PrintConsoleSummary(AuditReport report, string mdPath, string jsonPath)
    {
        var sc = report.Scorecard;
        Console.WriteLine($"[ShimAuditor] Hotfix: {report.Hotfix.SourcePath} ({report.Hotfix.TypeDefCount:N0} types, {report.Hotfix.UniqueMethodBodyCount:N0} bodies, md5={report.Hotfix.Md5})");
        Console.WriteLine($"[ShimAuditor] Combat BFS: {report.Hotfix.BfsVisitedMethodCount:N0} methods / {report.Hotfix.BfsVisitedTypeCount:N0} types -> {sc.CombatReachableCalls:N0} combat ext calls ({sc.TotalExternalCallsCataloged:N0} total full-DLL)");
        Console.WriteLine($"[ShimAuditor] Scorecard: P0 Critical={sc.CriticalCount}, P1 High={sc.HighCount}, P2 Medium={sc.MediumCount}, Low={sc.LowCount}, Ok={sc.OkCount}");
        Console.WriteLine($"[ShimAuditor] Details: ICalls={sc.CombatUnstrippedICalls}, Shadowing={sc.CombatShadowingAutoStubs}, Missing={sc.CombatMissingMembers}, TrueSyncAutoStubs={sc.TrueSyncCombatAutoStubs}, FieldIssues={sc.FieldIssueCount}, InheritIssues={sc.TypeInheritanceIssueCount}");
        Console.WriteLine($"[ShimAuditor] Contracts/Data: Weavers={sc.WeaverOkCount}OK/{sc.WeaverFailCount}FAIL, ContractFailures={sc.ContractFailures}, EnumDiffs={sc.EnumDiffCount}, BadTables={sc.DataTableMissingOrBad}");
        Console.WriteLine($"[ShimAuditor] Bundles: Scanned={report.AssetBundles.ScannedBundleCount} ({report.AssetBundles.ScanElapsedSeconds:F2}s), SchemaGaps={sc.AssetBundleFieldSchemaGaps}, SiblingGaps={sc.AssetBundleSiblingGaps}, DroppedGameplay={sc.AssetBundleDroppedGameplayClasses}, UnresolvedScripts={sc.AssetBundleUnresolvedScripts}, TypeTreeMismatches={sc.AssetBundleTypeTreeMismatches}");
        Console.WriteLine($"[ShimAuditor] Roster: {sc.CharactersReady}/{sc.CharacterCount} READY, {sc.CharactersWithKitBlockers} BLOCKED");

        var top = report.Members.Where(m => m.Risk is RiskLevel.Critical or RiskLevel.High).Take(12).ToList();
        if (top.Count > 0)
        {
            Console.WriteLine("[ShimAuditor] Top P0/P1 findings:");
            foreach (var m in top)
                Console.WriteLine($"  - [{m.Risk}/{m.Status}] {m.Assembly} {m.SignatureKey} ({m.CombatCallerCount} callers){(m.ShadowedBaseMember != null ? $" [shadows {m.ShadowedBaseMember}]" : "")}");
        }

        if (report.Diff != null)
        {
            var d = report.Diff;
            Console.WriteLine($"[ShimAuditor] Diff: +{d.AddedAssemblyRefs.Count}/-{d.RemovedAssemblyRefs.Count} AsmRefs, +{d.AddedTypeRefs.Count}/-{d.RemovedTypeRefs.Count} TypeRefs, +{d.AddedDirectMemberRefs.Count}/-{d.RemovedDirectMemberRefs.Count} DirectMRs, +{d.AddedCharacters.Count} chars, {d.NewBlockingCalls.Count} new blockers");
        }
        if (report.Baseline != null)
        {
            var b = report.Baseline;
            Console.WriteLine($"[ShimAuditor] Baseline delta: P0={b.CriticalDelta:+0;-0;0}, P1={b.HighDelta:+0;-0;0}, P2={b.MediumDelta:+0;-0;0}, Fixed={b.NewlyFixed.Count}, NewlyBlocked={b.NewlyBlocked.Count}");
        }
        if (!string.IsNullOrEmpty(mdPath)) Console.WriteLine($"[ShimAuditor] Markdown: {mdPath}");
        if (!string.IsNullOrEmpty(jsonPath)) Console.WriteLine($"[ShimAuditor] JSON:     {jsonPath}");
    }

    private static void AppendRiskTable(StringBuilder sb, string heading, List<MemberCatalogEntry> items)
    {
        sb.AppendLine(heading + $" ({items.Count})");
        sb.AppendLine();
        if (items.Count == 0)
        {
            sb.AppendLine("_None._");
            sb.AppendLine();
            return;
        }
        sb.AppendLine("| Status | Assembly | Signature | Ret/CB | Callers | Detail | Sample Callers |");
        sb.AppendLine("| --- | --- | --- | --- | ---: | --- | --- |");
        foreach (var m in items)
        {
            string flags = $"{(m.ReturnValueUsed ? "RET" : "-")}/{(m.HasCallbackParam ? "CB" : "-")}";
            string detail = m.ShadowedBaseMember != null ? $"Shadows `{m.ShadowedBaseMember}`"
                : m.Status is MemberStatus.UnstrippedInternalCall or MemberStatus.Tier3UnstrippedICall ? "Throws SecurityException"
                : m.Status == MemberStatus.Missing ? "Missing in target assembly"
                : m.ReturnValueUsed ? "Return value used (silent default)"
                : m.HasCallbackParam ? "Callback never invoked"
                : "";
            sb.AppendLine($"| `{m.Status}` | `{Esc(m.Assembly)}` | `{Esc(m.SignatureKey)}` | {flags} | {m.CombatCallerCount} | {Esc(detail)} | {Esc(string.Join(", ", m.SampleCombatCallers.Take(2)))} |");
        }
        sb.AppendLine();
    }

    private static void AppendList(StringBuilder sb, string heading, List<string> items, int limit)
    {
        if (items.Count == 0) return;
        sb.AppendLine($"{heading} ({items.Count})");
        sb.AppendLine();
        foreach (var item in items.Take(limit))
            sb.AppendLine($"- `{Esc(item)}`");
        if (items.Count > limit)
            sb.AppendLine($"- _...and {items.Count - limit} more (see JSON)._");
        sb.AppendLine();
    }

    private static void EnsureParentDir(string path)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
    }

    private static string Esc(string s) => (s ?? "").Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");
}
