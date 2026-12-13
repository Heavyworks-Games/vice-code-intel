using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace CodeIntel;

sealed class NotReadyException(string message) : Exception(message);
sealed class UserException(string message) : Exception(message);

/// <summary>One loaded code base: its projects, its Roslyn solution and its symbol graph, kept fresh as files change.</summary>
sealed partial class Host
{
    public readonly string Root;
    readonly string cacheDir;
    readonly Action<object> emit;

    public string State = "starting";     // starting | reading | indexing | ready | error
    public string Progress = "";
    public string? Error;
    DateTime errorAt;               // when the load failed: after RetryAfter, the next question tries again
    static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(5);
    public List<string> Solutions = new();
    public List<string> Notes = new();
    public List<ProjSnap> Projects = new();
    public Solution Solution = null!;
    public CodeIndex Index = new();
    public long ReadMs, IndexMs;
    public DateTime? ReadyAt;
    public DateTime LastUpdate;
    public bool FromCache;
    public int Generation;
    public bool Reloading;          // project files changed: a reload runs while the old index keeps answering
    public int IndexVersion;        // +1 for every applied change
    public long LastUpdateMs;       // how long the last change took to apply

    readonly SemaphoreSlim gate = new(1, 1);
    readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    CancellationTokenSource loadCts = new();
    FileSystemWatcher? watcher;
    readonly Dictionary<string, Unity.Layout?> layouts = new(StringComparer.OrdinalIgnoreCase);

    public Host(string root, string cacheDir, Action<object> emit)
    {
        Root = Paths.Norm(root);
        this.cacheDir = cacheDir;
        this.emit = emit;
        var period = Math.Clamp(TrimAfterSeconds / 3, 1, 30) * 1000;
        trimTimer = new Timer(_ => _ = TrimAsync(), null, period, period);
    }

    // ---------------------------------------------------------------- memory

    DateTime lastQuery = DateTime.Now;
    static readonly int TrimAfterSeconds = int.TryParse(Environment.GetEnvironmentVariable("CODEINTEL_TRIM_SECONDS"), out var t) && t > 0 ? t : 90;
    public int CompiledProjects => Solution == null ? 0 : Solution.Projects.Count(p => p.TryGetCompilation(out _));
    readonly Timer trimTimer;
    public void Touch() => lastQuery = DateTime.Now;

    /// <summary>
    /// Compilations (bodies, diagnostics, rename) hold most of the memory and only help the next few queries.
    /// After 90 s without queries, start again from a solution without them: the index keeps answering, and a
    /// compilation comes back on demand.
    /// </summary>
    async Task TrimAsync()
    {
        try
        {
            if (State != "ready" || (DateTime.Now - lastQuery).TotalSeconds < TrimAfterSeconds) return;
            if (!Solution.Projects.Any(p => p.TryGetCompilation(out _))) return;
            if (!await gate.WaitAsync(0)) return;
            try
            {
                var docs = new Dictionary<string, List<string>>();
                foreach (var p in Solution.Projects)
                    if (snapOf.TryGetValue(p.Id, out var snap)) docs[snap.Key] = p.Documents.Select(d => d.FilePath).Where(f => f != null).Select(f => f!).ToList();
                Projects = Projects.Select(p => docs.TryGetValue(p.Key, out var d) ? p.WithDocs(d) : p).ToList();
                Solution = BuildSolution(Projects);
                FixProjects(Index, Solution);
                lock (probes) probes.Clear();
            }
            finally { gate.Release(); }
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        }
        catch (Exception ex) { Console.Error.WriteLine("trim: " + ex.Message); }
    }

    void Say(string progress)
    {
        Progress = progress;
        emit(new { @event = "progress", state = State, progress });
    }

    public void Start() => _ = LoadAsync(force: false);

    /// <summary>Waits until the code is loaded, up to waitMs; throws NotReadyException with the progress otherwise.</summary>
    public async Task EnsureReady(int waitMs)
    {
        if (State == "ready") return;
        // A failed load is not final: a solution may have been added, or a project file fixed, since.
        if (State == "error" && DateTime.UtcNow - errorAt >= RetryAfter)
        {
            State = "starting";
            Error = null;
            _ = LoadAsync(force: false);
        }
        if (State == "error") throw new UserException($"Roslyn C# could not load {Root}: {Error}");
        if (waitMs > 0) await Task.WhenAny(ready.Task, Task.Delay(waitMs));
        if (State == "ready") return;
        if (State == "error") throw new UserException($"Roslyn C# could not load {Root}: {Error}");
        throw new NotReadyException($"Still loading the code ({State}: {Progress}). Try again in a little while.");
    }

    public async Task<T> Locked<T>(Func<Task<T>> fn)
    {
        await gate.WaitAsync();
        try { return await fn(); }
        finally { gate.Release(); }
    }

    // ---------------------------------------------------------------- loading

    string CacheFile => Path.Combine(cacheDir, "projects-" + CodeIndex.Sha(Root.ToLowerInvariant()) + ".json");
    string IndexFilePath => Path.Combine(cacheDir, "index-" + CodeIndex.Sha(Root.ToLowerInvariant()) + ".bin");
    static readonly string ServerVersion = typeof(Host).Assembly.ManifestModule.ModuleVersionId.ToString("N").Substring(0, 12);
    string indexKey = "";

    async Task LoadAsync(bool force)
    {
        var ct = loadCts.Token;
        var gen = ++Generation;
        var initial = State != "ready"; // a reload keeps answering from the old index until the new one is done
        void Phase(string s) { if (initial) State = s; }
        if (!initial) Reloading = true;
        try
        {
            var sw = Stopwatch.StartNew();
            Phase("reading");
            Say("Looking for solutions");
            StartWatching(); // changes made while loading are queued and applied once ready
            var solutions = SolutionFinder.Find(Root);
            if (solutions.Count == 0) throw new UserException("no .sln or .slnx file in this folder or two levels below it");
            var notes = new List<string>();
            var fp = Fingerprint.Of(Root, solutions);
            List<ProjSnap> raw;
            SnapCache? cache = null;
            if (!force && File.Exists(CacheFile))
            {
                try { cache = JsonSerializer.Deserialize<SnapCache>(File.ReadAllText(CacheFile)); } catch { cache = null; }
            }
            if (cache != null && cache.Version == new SnapCache().Version && cache.Fingerprint == fp)
            {
                raw = cache.Projects;
                notes.AddRange(cache.Notes);
                FromCache = true;
                Say("Project files unchanged: using the saved project list");
            }
            else
            {
                Say("Reading the projects with MSBuild (first time or project files changed)");
                var (list, msNotes) = await MsBuildLoad.LoadAsync(solutions, m => { Say(m); return Task.CompletedTask; }, ct);
                raw = list;
                notes.AddRange(msNotes);
                FromCache = false;
                try
                {
                    Directory.CreateDirectory(cacheDir);
                    File.WriteAllText(CacheFile, JsonSerializer.Serialize(new SnapCache { Fingerprint = fp, Solutions = solutions, Projects = raw, Notes = msNotes }));
                }
                catch (Exception ex) { notes.Add("Could not save the project cache: " + ex.Message); }
            }
            var projects = Normalizer.Normalize(raw, Root, notes);
            Reconciler.Reconcile(projects, notes);
            layouts.Clear();
            var solution = BuildSolution(projects);
            ReadMs = sw.ElapsedMilliseconds;

            Phase("indexing");
            sw.Restart();
            var key = fp + "|" + ServerVersion + "|" + string.Join(",", projects.Select(p => p.Key));
            CodeIndex? index = force ? null : IndexStore.Load(IndexFilePath, key);
            List<string> changed = new(), removed = new();
            if (index != null)
            {
                Say("Checking files against the saved index");
                var docs = IndexableDocs(solution).Select(d => d.path).ToList();
                var docSet = new HashSet<string>(docs, StringComparer.OrdinalIgnoreCase);
                foreach (var f in docs)
                {
                    string hash;
                    try { hash = CodeIndex.Sha(File.ReadAllText(f)); } catch { hash = ""; }
                    if (!index.Files.TryGetValue(f, out var rec) || rec.Hash != hash) changed.Add(f);
                }
                removed = index.Files.Keys.Where(f => !docSet.Contains(f)).ToList();
                if (changed.Count + removed.Count > Math.Max(150, docs.Count / 3)) index = null; // too much changed: start over
                else FixProjects(index, solution);
            }
            var fresh = index == null;
            index ??= await BuildIndexAsync(solution, ct);

            await gate.WaitAsync(ct);
            try
            {
                if (gen != Generation) return;
                Solutions = solutions;
                Notes = notes;
                Projects = projects;
                Index = index;
                indexKey = key;
                // a full build compiled everything: start from a solution without compilations (they come back on demand)
                Solution = fresh ? BuildSolution(projects) : solution;
                FixProjects(Index, Solution);
                if (!fresh && changed.Count + removed.Count > 0)
                {
                    Say($"Re-reading {changed.Count + removed.Count} changed files");
                    await RefreshAsync(changed, removed);
                }
                IndexMs = sw.ElapsedMilliseconds;
                IndexVersion++;
                Reloading = false;
                State = "ready";
                Error = null;
                ReadyAt = LastUpdate = DateTime.Now;
                Progress = $"{index.Files.Count} files, {index.Symbols.Count} symbols";
            }
            finally { gate.Release(); }
            ready.TrySetResult();
            if (fresh || changed.Count + removed.Count > 0) SaveIndexSoon(0);
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            emit(new { @event = "ready", files = index.Files.Count, symbols = index.Symbols.Count, edges = index.EdgeCount, readMs = ReadMs, indexMs = IndexMs, fromCache = FromCache, savedIndex = !fresh, refreshed = changed.Count + removed.Count });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (gen != Generation) return;
            Reloading = false;
            if (State == "ready") { emit(new { @event = "log", message = "Reload failed, keeping the previous index: " + ex.Message }); return; }
            State = "error";
            errorAt = DateTime.UtcNow;
            Error = ex is UserException ? ex.Message : ex.ToString();
            emit(new { @event = "error", message = Error });
        }
    }

    // ---------------------------------------------------------------- projects of a built solution

    /// <summary>The project data behind each Roslyn project id (ids of earlier builds stay: a few bytes each).</summary>
    readonly System.Collections.Concurrent.ConcurrentDictionary<ProjectId, ProjSnap> snapOf = new();

    Solution BuildSolution(List<ProjSnap> projects)
    {
        var (ws, ids) = WorkspaceBuilder.Build(projects);
        foreach (var p in projects) snapOf[ids[p.Key]] = p;
        return ws.CurrentSolution;
    }

    /// <summary>A copy kept only so its users compile against their own .NET (see Normalizer.Apply): never indexed, never asked.</summary>
    public bool IsShadow(Project p) => snapOf.TryGetValue(p.Id, out var s) && s.Shadow;

    Project? ProjectOfKey(Solution sol, string key) => sol.Projects.FirstOrDefault(p => snapOf.TryGetValue(p.Id, out var s) && s.Key == key);

    /// <summary>The document of a file, from its real project (not from a shadow copy).</summary>
    public Document? DocOf(string path, Solution? sol = null)
    {
        sol ??= Solution;
        Document? fallback = null;
        foreach (var id in sol.GetDocumentIdsWithFilePath(path))
        {
            var d = sol.GetDocument(id);
            if (d == null) continue;
            if (!IsShadow(d.Project)) return d;
            fallback ??= d;
        }
        return fallback;
    }

    /// <summary>Symbols loaded from disk know their project by name; give them the live project ids.</summary>
    void FixProjects(CodeIndex index, Solution solution)
    {
        var byName = solution.Projects.Where(p => !IsShadow(p)).GroupBy(p => p.Name).ToDictionary(g => g.Key, g => g.First().Id);
        foreach (var s in index.Symbols.Values) s.ProjectId = byName.TryGetValue(s.Project, out var id) ? id : null;
    }

    IEnumerable<(Project project, Document doc, string path)> IndexableDocs(Solution solution)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in solution.Projects)
        {
            if (IsShadow(p)) continue;
            foreach (var d in p.Documents)
            {
                if (d.FilePath == null) continue;
                var path = Paths.Norm(d.FilePath);
                if (Indexable(path) && seen.Add(path)) yield return (p, d, path);
            }
        }
    }

    /// <summary>Re-reads changed files (the solution already holds their text) and the files that used what they removed. Caller holds the gate.</summary>
    async Task<int> RefreshAsync(ICollection<string> touched, ICollection<string> removed)
    {
        var oldDeclared = new HashSet<string>(touched.Concat(removed).SelectMany(f => Index.Files.TryGetValue(f, out var r) ? r.Declared : new List<string>()));
        foreach (var f in removed) Index.RemoveFile(f);
        var newDeclared = new HashSet<string>();
        foreach (var f in touched.Where(Indexable)) newDeclared.UnionWith(await ReindexAsync(f));
        // symbols that disappeared (renamed, re-signed): files using them now hold stale edges; read them again
        var gone = oldDeclared.Where(id => !newDeclared.Contains(id) && !Index.Symbols.ContainsKey(id)).ToList();
        var touchedSet = new HashSet<string>(touched, StringComparer.OrdinalIgnoreCase);
        var dependents = gone.SelectMany(id => Index.InOf(id).Select(e => e.File)).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(f => !touchedSet.Contains(f)).Take(300).ToList();
        foreach (var f in dependents) await ReindexAsync(f);
        return dependents.Count;
    }

    Timer? saveTimer;
    volatile bool indexDirty;

    void SaveIndexSoon(int ms)
    {
        indexDirty = true;
        saveTimer ??= new Timer(_ => SaveIndexNow(), null, Timeout.Infinite, Timeout.Infinite);
        saveTimer.Change(ms, Timeout.Infinite);
    }

    void SaveIndexNow()
    {
        if (State != "ready") return;
        gate.Wait();
        try
        {
            Directory.CreateDirectory(cacheDir);
            IndexStore.Save(Index, IndexFilePath, indexKey);
            indexDirty = false;
        }
        catch (Exception ex) { emit(new { @event = "log", message = "Could not save the index: " + ex.Message }); }
        finally { gate.Release(); }
    }

    public bool Indexable(string path) =>
        Paths.Under(path, Root) && !Normalizer.IsGenerated(path) && !Paths.InSkippedDir(path, Root);

    async Task<CodeIndex> BuildIndexAsync(Solution solution, CancellationToken ct)
    {
        var index = new CodeIndex();
        foreach (var p in solution.Projects)
            if (!IsShadow(p) && p.Name.Contains("Test", StringComparison.OrdinalIgnoreCase)) index.TestProjects.Add(p.Name);
        var work = IndexableDocs(solution).Select(x => (x.project, x.doc)).ToList();
        var done = 0;
        var results = new System.Collections.Concurrent.ConcurrentBag<CodeIndex.FileResult>();
        var dop = Math.Clamp(Environment.ProcessorCount / 2, 1, 6);
        // compile project by project (a compilation is shared by all its files), files in parallel
        foreach (var g in work.GroupBy(w => w.project.Id))
        {
            var project = g.First().project;
            Say($"Compiling {project.Name}");
            var comp = await project.GetCompilationAsync(ct);
            if (comp == null) continue;
            await Parallel.ForEachAsync(g, new ParallelOptions { MaxDegreeOfParallelism = dop, CancellationToken = ct }, async (w, c) =>
            {
                var tree = await w.doc.GetSyntaxTreeAsync(c);
                if (tree == null) return;
                var model = comp.GetSemanticModel(tree);
                results.Add(CodeIndex.IndexFile(tree, model, w.project, Root, c));
                var n = Interlocked.Increment(ref done);
                if (n % 100 == 0) Say($"Indexing {n}/{work.Count} files");
            });
        }
        foreach (var r in results) index.AddFile(r);
        return index;
    }

    // ---------------------------------------------------------------- watching

    readonly HashSet<string> pending = new(StringComparer.OrdinalIgnoreCase);
    Timer? flushTimer;
    bool reloadPending;
    long lastEventTicks;
    Task flushTask = Task.CompletedTask;

    static readonly string[] StructureExts = { ".csproj", ".sln", ".slnx", ".props", ".targets", ".asmdef", ".asmref" };

    void StartWatching()
    {
        if (watcher != null) return;
        try
        {
            watcher = new FileSystemWatcher(Root)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            };
            FileSystemEventHandler on = (_, e) => Queue(e.FullPath);
            watcher.Changed += on;
            watcher.Created += on;
            watcher.Deleted += on;
            watcher.Renamed += (_, e) => { Queue(e.OldFullPath); Queue(e.FullPath); };
            watcher.Error += (_, _) => { lock (pending) reloadPending = true; Schedule(1500); };
            watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) { emit(new { @event = "log", message = "File watching is off: " + ex.Message }); }
    }

    void Queue(string path)
    {
        var ext = Path.GetExtension(path);
        var isCs = ext.Equals(".cs", StringComparison.OrdinalIgnoreCase);
        var isStructure = StructureExts.Any(x => x.Equals(ext, StringComparison.OrdinalIgnoreCase));
        if (!isCs && !isStructure) return;
        var full = Paths.Norm(path);
        if (Paths.InSkippedDir(full, Root)) return;
        lock (pending)
        {
            if (isStructure) reloadPending = true;
            else pending.Add(full);
            lastEventTicks = DateTime.UtcNow.Ticks;
        }
        Schedule(isStructure ? 3000 : 400);
    }

    void Schedule(int ms)
    {
        lock (pending)
        {
            flushTimer ??= new Timer(_ => _ = RunFlush(), null, Timeout.Infinite, Timeout.Infinite);
            flushTimer.Change(ms, Timeout.Infinite);
        }
    }

    /// <summary>Flushes run one after another; a question can wait for the one running.</summary>
    Task RunFlush()
    {
        lock (pending)
        {
            flushTask = flushTask.ContinueWith(_ => FlushAsync(), TaskScheduler.Default).Unwrap();
            return flushTask;
        }
    }

    /// <summary>
    /// Before answering: apply the edits saved just before the question (an agent edits a file, then asks).
    /// Waits for the file events to settle (at most about a second), so an answer never comes from the code before the edit.
    /// Changed project files only start a reload: the old index answers until it is done (status says so).
    /// </summary>
    public async Task CatchUpAsync()
    {
        if (State != "ready" || watcher == null) return;
        for (var i = 0; ; i++)
        {
            long last;
            int files;
            bool reload;
            Task running;
            lock (pending) { last = lastEventTicks; files = pending.Count; reload = reloadPending; running = flushTask; }
            if (files == 0 && !reload)
            {
                if (!running.IsCompleted) await running;
                return;
            }
            var quiet = (DateTime.UtcNow.Ticks - last) / TimeSpan.TicksPerMillisecond;
            if (quiet >= 150 || i >= 8) break;
            await Task.Delay((int)Math.Max(20, 150 - quiet));
        }
        await RunFlush();
    }

    async Task FlushAsync()
    {
        string[] files;
        bool reload;
        lock (pending)
        {
            files = pending.ToArray();
            pending.Clear();
            reload = reloadPending;
            reloadPending = false;
        }
        if (State != "ready") { if (files.Length > 0 || reload) { lock (pending) { foreach (var f in files) pending.Add(f); reloadPending |= reload; } Schedule(2000); } return; }
        try
        {
            if (reload)
            {
                // project structure changed: re-read (the content fingerprint skips MSBuild when nothing really changed)
                emit(new { @event = "log", message = "Project files changed: reloading" });
                _ = ReloadAsync(force: false);
                return;
            }
            if (files.Length > 0) await UpdateFilesAsync(files);
        }
        catch (Exception ex) { emit(new { @event = "log", message = "Update failed: " + ex.Message }); }
    }

    public async Task ReloadAsync(bool force)
    {
        loadCts.Cancel();
        loadCts = new CancellationTokenSource();
        await LoadAsync(force);
    }

    Unity.Layout? LayoutOf(string dir)
    {
        if (!layouts.TryGetValue(dir, out var l)) layouts[dir] = l = Unity.Find(dir);
        return l;
    }

    static SourceText ReadText(string path)
    {
        for (var i = 0; ; i++)
        {
            try
            {
                using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return SourceText.From(s, Encoding.UTF8, checksumAlgorithm: SourceHashAlgorithm.Sha256);
            }
            catch (IOException) when (i < 4) { Thread.Sleep(60); }
        }
    }

    /// <summary>Applies edited / new / deleted .cs files to the solution and re-indexes them (and files that used what they removed).</summary>
    public async Task<object> UpdateFilesAsync(IEnumerable<string> paths)
    {
        return await Locked(async () =>
        {
            var sw = Stopwatch.StartNew();
            var sol = Solution;
            var touched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var removed = new List<string>();
            foreach (var path in paths)
            {
                var ids = sol.GetDocumentIdsWithFilePath(path);
                if (File.Exists(path))
                {
                    var text = ReadText(path);
                    if (ids.Length > 0)
                    {
                        var same = true;
                        foreach (var id in ids)
                        {
                            var doc = sol.GetDocument(id);
                            if (doc != null && doc.TryGetText(out var old) && old.ContentEquals(text)) continue;
                            same = false;
                            sol = sol.WithDocumentText(id, text, PreservationMode.PreserveIdentity);
                        }
                        if (!same) touched.Add(path);
                    }
                    else
                    {
                        var owner = Reconciler.OwnerOf(Projects, path, LayoutOf);
                        var project = owner == null ? null : ProjectOfKey(sol, owner.Key);
                        if (project == null) continue;
                        sol = sol.AddDocument(DocumentId.CreateNewId(project.Id), Path.GetFileName(path), text, filePath: path);
                        owner!.Docs.Add(path);
                        // its shadow copies compile the same folders: give them the new file too
                        var dir = Path.GetDirectoryName(path);
                        foreach (var sh in Projects.Where(x => x.Shadow && x.ShadowOf == owner.Key && x.Docs.Any(d => Paths.Cmp.Equals(Path.GetDirectoryName(d), dir))))
                            if (ProjectOfKey(sol, sh.Key) is Project sp)
                            {
                                sol = sol.AddDocument(DocumentId.CreateNewId(sp.Id), Path.GetFileName(path), text, filePath: path);
                                sh.Docs.Add(path);
                            }
                        touched.Add(path);
                    }
                }
                else if (ids.Length > 0)
                {
                    foreach (var id in ids) sol = sol.RemoveDocument(id);
                    foreach (var p in Projects) p.Docs.Remove(path);
                    removed.Add(path);
                }
            }
            if (touched.Count == 0 && removed.Count == 0) return (object)new { files = 0 };
            Solution = sol;

            var dependents = await RefreshAsync(touched, removed);
            LastUpdate = DateTime.Now;
            IndexVersion++;
            LastUpdateMs = sw.ElapsedMilliseconds;
            SaveIndexSoon(30_000);
            var result = new { files = touched.Count + removed.Count, dependents, ms = sw.ElapsedMilliseconds };
            emit(new { @event = "updated", result.files, result.dependents, result.ms });
            return result;
        });
    }

    async Task<IEnumerable<string>> ReindexAsync(string path)
    {
        var doc = DocOf(path);
        if (doc == null) { Index.RemoveFile(path); return Array.Empty<string>(); }
        var comp = await doc.Project.GetCompilationAsync();
        var tree = await doc.GetSyntaxTreeAsync();
        if (comp == null || tree == null) return Array.Empty<string>();
        var r = CodeIndex.IndexFile(tree, comp.GetSemanticModel(tree), doc.Project, Root, CancellationToken.None);
        Index.AddFile(r);
        return r.Rec.Declared;
    }

    public void Dispose()
    {
        loadCts.Cancel();
        trimTimer.Dispose();
        watcher?.Dispose();
        flushTimer?.Dispose();
        if (indexDirty) SaveIndexNow();
    }
}
