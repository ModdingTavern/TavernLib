using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MelonLoader.Utils;
using TavernLib.Backend.Server.Configs;

namespace TavernLib.Backend.Mods;

// Headless-server reconcile of Mods/ against a modlist. Only mods listing the server target are this pass's
// to switch on or off, and an unwanted one is disabled, never deleted. "Wanted" includes each listed mod's
// dependency closure, which the list never names.
public static class ModReconciler
{
    private const string Target = ModManagerConstants.TargetServer;
    private const int MaxSeconds = 300;

    public static void ReconcileModList(string modsListPathArg)
    {
        TavernLogger.Msg("mod reconcile: running before mods load (OnEarlyInitializeMelon).");
        try
        {
            // The manifest scene name for the arguments SceneIndexPatches reads.
            var scene = CommandLineArguments.Contains(TavernArgs.TutorialScene) ? "tutorial"
                : CommandLineArguments.Contains(TavernArgs.QuestScene) ? "quest"
                : "normal";
            // Combine keeps a rooted path as it is.
            var path = Path.Combine(TavernDirectories.ModdingTavern, modsListPathArg);
            // A missing file is a typo, not an empty list, which would disable every managed mod.
            if (!File.Exists(path))
            {
                TavernLogger.Error($"mod reconcile: modlist file '{path}' does not exist; skipping reconcile and booting with Mods/ unchanged. Fix the /modlist path or create the file.");
                return;
            }

            var modsList = new ModsListConfig(path);
            modsList.ReadFromFile();
            var trustedRepos = new TrustedReposConfig(TavernDirectories.ModRepos);
            trustedRepos.ReadFromFile();
            Reconcile(MelonEnvironment.GameRootDirectory, modsList.LastRead, trustedRepos.LastRead.EffectiveRepoUrls(), scene);
        }
        catch (Exception e)
        {
            TavernLogger.Error($"mod reconcile: couldn't read '{modsListPathArg}' or reconcile failed ({e}); booting with Mods/ unchanged.");
        }
    }

    public static void Reconcile(string gameDir, ModsList modsList, List<string> repos, string scene)
    {
        using var http = new NativeHttp();
        new Pass(gameDir, http, repos, scene).Run(modsList);
    }

    private sealed class Pass(string gameDir, NativeHttp http, List<string> repos, string scene)
    {
        private readonly DateTime _deadline = DateTime.UtcNow.AddSeconds(MaxSeconds);
        private readonly ModRepoClient _client = new(http, repos, DateTime.UtcNow.AddSeconds(MaxSeconds));
        // Listed but left out, with why, for the disable pass to report.
        private readonly Dictionary<string, string> _skipped = new();
        private Dictionary<string, InstalledModInfo> _installed;
        private ModIndex _index;
        // Per-pass verdicts, so a dependency or library shared by several listed mods is hashed once.
        private readonly Dictionary<string, bool?> _modVerified = new();
        private readonly Dictionary<string, bool?> _libVerified = new();

        // Fetched on first use: an empty modlist never needs it.
        private ModIndex Index => _index ??= FetchIndex();

        private string SceneReason => $"it doesn't work in the {scene} scene this server runs";

        private ModIndex FetchIndex()
        {
            try
            {
                return _client.FetchIndexes();
            }
            catch (Exception e)
            {
                TavernLogger.Warn($"mod reconcile: couldn't fetch any repo index ({e.Message}); proceeding with whatever's already installed.");
                return [];
            }
        }

        // A build installed only for client_windows in the same folder is a player's, not ours.
        private bool RunsHere(string id) => _installed.TryGetValue(id, out var info) && info.Record.Lists(Target);

        public void Run(ModsList modsList)
        {
            var installed = ModInstaller.ScanMods(gameDir).Installed;
            _installed = installed.ToDictionary(m => m.Record.Id);
            var entries = (modsList.Mods ?? []).Select(ModsList.ParseEntry).ToList();
            var keepIds = new HashSet<string>();

            for (var i = 0; i < entries.Count; i++)
            {
                if (DateTime.UtcNow > _deadline)
                {
                    TavernLogger.Warn($"mod reconcile: exceeded its {MaxSeconds}s budget with {entries.Count - i} mod(s) left unprocessed; booting with whatever's already installed for them.");
                    // Anything not reached keeps what's on disk rather than being disabled as unwanted.
                    foreach (var (id, _) in entries.Skip(i))
                    {
                        if (_installed.TryGetValue(id, out var left) && !ModManifest.RunsIn(left.Record.Scenes, scene))
                            _skipped[id] = SceneReason;
                        else
                            AddInstalledClosure(id, keepIds);
                    }
                    break;
                }
                keepIds.UnionWith(ReconcileOne(entries[i]));
            }

            // Re-enable what's kept, such as a mod disabled by hand that's back in the list.
            foreach (var id in keepIds.Where(RunsHere))
            {
                try
                {
                    if (ModInstaller.SetEnabled(gameDir, id, true))
                        TavernLogger.Msg($"mod reconcile: re-enabled '{id}'.");
                }
                catch (Exception e)
                {
                    TavernLogger.Warn($"mod reconcile: couldn't re-enable '{id}' ({e.Message}); leaving it as it is.");
                }
            }

            foreach (var id in installed.Where(m => m.Enabled && m.Record.Lists(Target)).Select(m => m.Record.Id).Where(id => !keepIds.Contains(id)))
            {
                try
                {
                    if (ModInstaller.SetEnabled(gameDir, id, false))
                        TavernLogger.Msg($"mod reconcile: disabled '{id}' ("
                            + (_skipped.TryGetValue(id, out var why) ? why : "no longer in the configured mods list") + ").");
                }
                catch (Exception e)
                {
                    TavernLogger.Warn($"mod reconcile: couldn't disable '{id}' ({e.Message}); it stays enabled.");
                }
            }

            // The host's choice, so only a warning. Needs the index, which an empty list never fetched.
            if (_index == null) return;
            var running = keepIds.Where(RunsHere).ToDictionary(id => id, id => _installed[id].Record.Version);
            foreach (var inc in _index.Clashes(running))
            {
                var ids = inc.Below.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
                TavernLogger.Warn($"mod reconcile: '{ids[0]}' and '{ids[1]}' don't work together ({inc.Note}); "
                                  + "both are in the configured mods list, so both stay enabled.");
            }
        }

        // A modlist entry for a mod its source has replaced means the replacement, at its latest, as the
        // launcher's modlist import reads it. Once the replacement is in, the old mod is disabled below.
        // Needs the index; when it can't be fetched the entry stands as written.
        private (string Id, string PinnedVersion) Replace((string Id, string PinnedVersion) entry)
        {
            if (ModIndex.ReplacementOfUnlisted(Index, entry.Id) is not { } rep) return Unwithdraw(entry);
            TavernLogger.Msg($"mod reconcile: '{entry.Id}' has been replaced by '{rep.By}'"
                             + (string.IsNullOrEmpty(rep.Note) ? "" : $" ({rep.Note})") + $"; using '{rep.By}' instead.");
            return (rep.By, null);
        }

        // An entry for an exact withdrawn version means that major's latest, else the mod's latest. The index
        // never lists a withdrawn version, so the latest never is one. Twin of repos.py's unwithdrawn.
        private (string Id, string PinnedVersion) Unwithdraw((string Id, string PinnedVersion) entry)
        {
            if (entry.PinnedVersion == null || Index.WithdrawalOf(entry.Id, entry.PinnedVersion) is not { } gone)
                return entry;
            var major = ModVersion.TryParse(entry.PinnedVersion, out var pinned) ? pinned.Major : (int?)null;
            var latest = Index.Where(s => s.Id == entry.Id && s.Major == major).Select(s => s.Highest)
                .OrderByDescending(v => v).Select(v => v.ToString()).FirstOrDefault();
            TavernLogger.Warn($"mod reconcile: '{entry.Id}' {entry.PinnedVersion} has been withdrawn ({gone.Reason}); "
                              + $"using {(latest ?? "its latest")} instead.");
            return (entry.Id, latest);
        }

        // Off the records, with no network, so a repo outage never disables a dependency. An id with no server
        // build is added unwalked, for the caller's missing-dependency check.
        private void AddInstalledClosure(string modId, HashSet<string> into)
        {
            if (!into.Add(modId) || !RunsHere(modId)) return;
            foreach (var depId in _installed[modId].Record.Dependencies?.Keys ?? Enumerable.Empty<string>())
                AddInstalledClosure(depId, into);
        }

        private HashSet<string> InstalledClosure(string rootId)
        {
            var closure = new HashSet<string>();
            AddInstalledClosure(rootId, closure);
            return closure;
        }

        // Dependencies are checked here because nothing else ever re-checks them.
        private string FindDamage(string rootId)
        {
            foreach (var id in InstalledClosure(rootId).Where(RunsHere).OrderBy(x => x, StringComparer.Ordinal))
            {
                var record = _installed[id].Record;
                if (Memo(_modVerified, id, () => ModInstaller.VerifyTarget(gameDir, record, Target)) == false)
                    return $"'{id}' {record.Version} is damaged (its {Target} files no longer match what was installed)";
                foreach (var lib in record.InstalledFor(Target).Libraries ?? [])
                    if (Memo(_libVerified, lib, () => ModInstaller.VerifyLibrary(gameDir, lib)) == false)
                        return $"library '{lib}' (pinned by '{id}') is damaged";
            }
            return null;
        }

        private static bool? Memo(Dictionary<string, bool?> memo, string key, Func<bool?> verify)
        {
            if (!memo.TryGetValue(key, out var verdict)) memo[key] = verdict = verify();
            return verdict;
        }

        private void InstallClosure(ModManifest target, List<ModManifest> deps, List<LibraryDependency> libs)
        {
            try
            {
                // Root last, so a failure partway leaves new dependencies beside the old root, which still loads.
                // What is already here intact is left alone, as install.py's install_mod_set does.
                foreach (var m in deps.Where(d => !Intact(d))) ModInstaller.InstallMod(gameDir, http, m, Target, _deadline);
                foreach (var lib in libs.Where(l => ModInstaller.VerifyLibrary(gameDir, l.Filename, l.Sha256) != true))
                    ModInstaller.InstallLibraryDependency(gameDir, http, lib, _deadline);
                ModInstaller.InstallMod(gameDir, http, target, Target, _deadline);
            }
            finally
            {
                // Even after a partial failure, so later entries sharing these see what is on disk now.
                foreach (var m in deps.Append(target))
                {
                    _modVerified.Remove(m.Id);
                    if (ModRecord.Read(gameDir, m.Id, out var enabled) is { } record)
                        _installed[m.Id] = new InstalledModInfo { Record = record, Enabled = enabled };
                }
                foreach (var lib in libs) _libVerified.Remove(lib.Filename);
            }
        }

        private bool Intact(ModManifest m) =>
            RunsHere(m.Id) && _installed[m.Id].Record.Version == m.Version
            && Memo(_modVerified, m.Id, () => ModInstaller.VerifyTarget(gameDir, _installed[m.Id].Record, Target)) != false;

        // The repo the index says hosts the mod, as resolve.py's _index_source prefers.
        private string PreferredRepo((string Id, string PinnedVersion) entry)
        {
            int? major = entry.PinnedVersion != null && ModVersion.TryParse(entry.PinnedVersion, out var pinned) ? pinned.Major : null;
            return Index.Where(s => s.Id == entry.Id && (major == null || s.Major == major))
                .OrderByDescending(s => s.Highest)
                .FirstOrDefault()?.SourceRepo;
        }

        // Returns every id the entry accounts for. On any failure the on-disk closure is kept, the listed
        // mod's too when it was replaced, so an outage degrades to "keep what's installed".
        private HashSet<string> ReconcileOne((string Id, string PinnedVersion) listed)
        {
            var keep = new HashSet<string>();
            var entry = Replace(listed);
            _installed.TryGetValue(entry.Id, out var existing);
            try
            {
                var preferRepo = PreferredRepo(entry);
                var target = entry.PinnedVersion != null
                    ? _client.FetchManifest(entry.Id, entry.PinnedVersion, preferRepo)
                    : _client.FetchLatest(entry.Id, preferRepo);

                // Skipped, not refused: nobody is there to ask, and booting without it beats booting something
                // that can't run here.
                if (target.ArtifactFor(Target) == null)
                {
                    TavernLogger.Warn($"mod reconcile: '{entry.Id}' {target.Version} has no {Target} build; skipped.");
                    _skipped[entry.Id] = $"it has no {Target} build";
                    return keep;
                }
                if (!ModManifest.RunsIn(target.Scenes, scene))
                {
                    TavernLogger.Warn($"mod reconcile: '{entry.Id}' {target.Version} works in the "
                        + $"{string.Join(", ", target.Scenes)} scene(s), not the {scene} scene this server runs; skipped.");
                    _skipped[entry.Id] = SceneReason;
                    return keep;
                }

                var fetched = new Dictionary<(string, string), ModManifest>();
                ModManifest Fetch(string id, string version, string sourceRepo) =>
                    fetched.TryGetValue((id, version), out var m) ? m : fetched[(id, version)] = _client.FetchManifest(id, version, sourceRepo);

                List<ModManifest> ResolveDeps() => ModDependencyResolver.ResolveDependencies(target, Index, Fetch, Target);

                var needsInstall = !RunsHere(entry.Id) || existing.Record.Version != target.Version;
                List<ModManifest> deps = null;

                // Right version, but maybe the wrong bytes.
                if (!needsInstall)
                {
                    var damage = FindDamage(entry.Id);
                    // A missing dependency was deleted or never had a server build; only resolving tells which.
                    if (damage == null && InstalledClosure(entry.Id).Any(id => !RunsHere(id)))
                    {
                        deps = ResolveDeps();
                        var lost = deps.FirstOrDefault(d => !RunsHere(d.Id));
                        if (lost != null) damage = $"dependency '{lost.Id}' is missing";
                    }
                    if (damage != null)
                    {
                        TavernLogger.Warn($"mod reconcile: {damage}. Reinstalling '{entry.Id}' and its dependencies.");
                        needsInstall = true;
                    }
                }

                if (!needsInstall)
                {
                    if (ModInstaller.RefreshRecordMetadata(gameDir, target))
                        TavernLogger.Msg($"mod reconcile: refreshed '{entry.Id}' record metadata "
                                         + $"(parity_required now {target.ParityRequired}, scenes now "
                                         + (target.Scenes == null ? "all" : string.Join(", ", target.Scenes)) + ").");
                    AddInstalledClosure(entry.Id, keep);
                    // A dependency the record names by a replaced id resolved to its replacement.
                    if (deps != null) keep.UnionWith(deps.Select(d => d.Id));
                    return keep;
                }

                deps ??= ResolveDeps();
                var libs = ModInstaller.CollectLibraryDependencies(gameDir, deps.Prepend(target).ToList(), Target);
                InstallClosure(target, deps, libs);
                TavernLogger.Msg($"mod reconcile: installed '{entry.Id}' {target.Version} ({Target}).");

                keep.Add(target.Id);
                keep.UnionWith(deps.Select(d => d.Id));
                return keep;
            }
            catch (Exception e)
            {
                // The record knows its scenes, so an unreachable repo can't let back in a mod this scene rules out.
                if (existing != null && !ModManifest.RunsIn(existing.Record.Scenes, scene))
                {
                    _skipped[entry.Id] = SceneReason;
                    return keep;
                }
                // From _installed, not existing: a partial install may have just written the record.
                if (RunsHere(entry.Id))
                    TavernLogger.Warn($"mod reconcile: couldn't resolve/update '{entry.Id}' ({e.Message}); keeping the installed {_installed[entry.Id].Record.Version}.");
                else
                    TavernLogger.Warn($"mod reconcile: couldn't resolve/install '{entry.Id}' ({e.Message}); the server will boot without it.");
                AddInstalledClosure(entry.Id, keep);
                AddInstalledClosure(listed.Id, keep);
                return keep;
            }
        }
    }
}
