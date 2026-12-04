using System.Text.Json;
using OspreyRelay.Core.Config;
using OspreyRelay.Core.Logging;
using OspreyRelay.Fax.Model;
using OspreyRelay.Fax.Routing;

namespace OspreyRelay.Fax.Queue;

/// <summary>
/// The outbound fax queue. Jobs are kept on disk (ProgramData\&lt;product&gt;\fax\queue\&lt;id&gt;.json +
/// .tif) so a restart or reboot never loses a fax. Finished batches move to fax\sent\yyyy\MM.
///
/// Scheduling:
///  - every gateway runs at most its MaxConcurrentCalls at once (an HT813 = 1); many gateways run in parallel;
///  - a busy line is not a failed attempt: the job simply waits for a free channel;
///  - jobs from one email go one at a time in the order written when SendInSequence is on;
///  - a job pinned to a line (ChosenGateway) only uses another line if the sender allowed fallback;
///  - retryable failures (busy, no answer, dropped call) are retried after RetryDelayMinutes,
///    up to MaxAttempts; a retry prefers a gateway the job has not failed on yet.
/// </summary>
public sealed class FaxQueue : IAsyncDisposable
{
    private readonly ConfigManager _config;
    private readonly RelayLogger _logger;
    private readonly string _queueDir, _sentDir;
    private readonly Func<FaxJob, CancellationToken, Task<FaxResult>> _send;
    private readonly GatewayCapacity _capacity = new();
    private readonly Dictionary<string, FaxJob> _jobs = new();
    private readonly Dictionary<string, Task> _running = new();
    private readonly Dictionary<string, FaxJob> _finishing = new();   // batch done, not yet in the sent folder
    private readonly object _gate = new();
    private readonly SemaphoreSlim _signal = new(0, int.MaxValue);
    private CancellationTokenSource? _cts;
    private Task? _loop;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>Raised after a job changes state (queued, dialling, retry, finished). Handlers must not throw.</summary>
    public event Func<FaxJob, Task>? JobChanged;

    /// <summary>Raised once when every job of a batch has finished — the receipt goes out here.</summary>
    public event Func<IReadOnlyList<FaxJob>, Task>? BatchCompleted;

    public FaxQueue(ConfigManager config, RelayLogger logger, string faxDir,
                    Func<FaxJob, CancellationToken, Task<FaxResult>> send)
    {
        _config = config;
        _logger = logger;
        _queueDir = Path.Combine(faxDir, "queue");
        _sentDir = Path.Combine(faxDir, "sent");
        _send = send;
    }

    private FaxConfig Cfg => _config.Config.Fax;

    // ── Lifecycle ────────────────────────────────────────────────────────────

    public void Start()
    {
        if (_loop != null) return;
        Directory.CreateDirectory(_queueDir);
        LoadPending();
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    public async Task StopAsync()
    {
        if (_cts == null) return;
        _cts.Cancel();
        try { if (_loop != null) await _loop; } catch (OperationCanceledException) { }
        Task[] running;
        lock (_gate) running = _running.Values.ToArray();
        try { await Task.WhenAll(running).WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
        _cts.Dispose();
        _cts = null;
        _loop = null;
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    // ── Public operations ────────────────────────────────────────────────────

    /// <summary>Adds the jobs of one request. They are on disk before this returns.</summary>
    public async Task EnqueueAsync(IReadOnlyList<FaxJob> jobs)
    {
        Directory.CreateDirectory(_queueDir);
        foreach (var job in jobs)
        {
            job.Pages = job.Document.PageCount;
            job.State = FaxJobState.Queued;
            File.WriteAllBytes(Path.Combine(_queueDir, job.Id + ".tif"), job.Document.Tiff);
            Save(job);
            lock (_gate) _jobs[job.Id] = job;
        }
        foreach (var job in jobs) await RaiseChanged(job);
        _signal.Release();
    }

    /// <summary>Jobs still in the queue (newest last).</summary>
    public List<FaxJob> Pending()
    {
        lock (_gate) return _jobs.Values.OrderBy(j => j.CreatedUtc).ThenBy(j => j.Order).ToList();
    }

    /// <summary>
    /// Finished jobs, newest first: those in the sent folder, plus any that have finished but are not
    /// there yet (waiting for the rest of their batch or for the receipt to go out).
    /// <paramref name="search"/> matches destination, requester, subject or line.
    /// <see cref="FaxJob.Document"/> is null on the returned jobs.
    /// </summary>
    public List<FaxJob> Sent(string? search = null, int max = 500)
    {
        search = search?.Trim();
        bool Matches(FaxJob j) => string.IsNullOrEmpty(search) ||
            new[] { j.Destination, j.RequestedBy, j.RequestedByUser, j.Subject, j.UsedGateway }
                .Any(v => v?.Contains(search, StringComparison.OrdinalIgnoreCase) == true);

        // Memory first: a job being moved while the folder is read is then seen at least once.
        var found = new Dictionary<string, FaxJob>();
        lock (_gate)
            foreach (var j in _jobs.Values.Concat(_finishing.Values))
                if (IsFinal(j.State) && Matches(j)) found[j.Id] = Snapshot(j);

        int fromDisk = 0;
        foreach (var month in SentMonths())
        {
            if (fromDisk >= max) break;   // older months can't hold anything newer
            string[] files;
            try { files = Directory.GetFiles(month, "*.json"); } catch (IOException) { continue; }
            foreach (var file in files)
                if (ReadRecord(file) is { } job && Matches(job)) { found[job.Id] = job; fromDisk++; }
        }

        return found.Values.OrderByDescending(j => j.CompletedUtc ?? j.CreatedUtc).Take(Math.Max(0, max)).ToList();
    }

    /// <summary>A job still in the queue or a sent one; null if unknown.</summary>
    public FaxJob? Find(string id)
    {
        if (!IsJobId(id)) return null;
        lock (_gate)
            if (_jobs.TryGetValue(id, out var job) || _finishing.TryGetValue(id, out job)) return job;
        foreach (var month in SentMonths())
        {
            var file = Path.Combine(month, id + ".json");
            if (File.Exists(file)) return ReadRecord(file);
        }
        return null;
    }

    /// <summary>The fax pages of a pending or sent job; null if unknown.</summary>
    public byte[]? GetTiff(string id)
    {
        if (!IsJobId(id)) return null;
        // Queue first: a job only ever moves from there to the sent folder.
        return ReadIfThere(Path.Combine(_queueDir, id + ".tif"))
            ?? SentMonths().Select(m => ReadIfThere(Path.Combine(m, id + ".tif"))).FirstOrDefault(b => b != null);
    }

    /// <summary>Job ids can come from a URL: nothing else may reach the file system.</summary>
    private static bool IsJobId(string? id) => id is { Length: 32 } && id.All(char.IsAsciiHexDigitLower);

    /// <summary>The sent\yyyy\MM folders, newest first.</summary>
    private List<string> SentMonths()
    {
        if (!Directory.Exists(_sentDir)) return new();
        return Directory.GetDirectories(_sentDir).OrderByDescending(d => d, StringComparer.Ordinal)
            .SelectMany(y => Directory.GetDirectories(y).OrderByDescending(d => d, StringComparer.Ordinal))
            .ToList();
    }

    private static FaxJob? ReadRecord(string file)
    {
        try { return JsonSerializer.Deserialize<FaxJob>(File.ReadAllText(file)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private static byte[]? ReadIfThere(string file)
    {
        try { return File.ReadAllBytes(file); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    /// <summary>A copy of a job's record, without its pages.</summary>
    private static FaxJob Snapshot(FaxJob job) => JsonSerializer.Deserialize<FaxJob>(JsonSerializer.Serialize(job, Json))!;

    /// <summary>Cancels a job that has not started dialling. Returns false if it is unknown or in a call.</summary>
    public async Task<bool> CancelAsync(string id)
    {
        FaxJob? job;
        lock (_gate)
        {
            if (!_jobs.TryGetValue(id, out job) || job.State != FaxJobState.Queued) return false;
            job.State = FaxJobState.Cancelled;
            job.CompletedUtc = DateTime.UtcNow;
        }
        Save(job);
        await RaiseChanged(job);
        await FinishBatchIfDone(job.BatchId);
        return true;
    }

    /// <summary>Writes a job's record (e.g. after a log row id was added).</summary>
    public void Save(FaxJob job)
    {
        var path = Path.Combine(_queueDir, job.Id + ".json");
        if (!File.Exists(Path.Combine(_queueDir, job.Id + ".tif"))) return;   // already moved to sent
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(job, Json));
        File.Move(path + ".tmp", path, overwrite: true);
    }

    // ── Scheduler ────────────────────────────────────────────────────────────

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                foreach (var failed in Dispatch(ct))
                {
                    SaveQuiet(failed);
                    _logger.Error($"Fax to {failed.Destination} FAILED: {failed.LastResult?.Error}");
                    await RaiseChanged(failed);
                    await FinishBatchIfDone(failed.BatchId);
                }
            }
            catch (Exception ex) { _logger.Error($"Fax queue: {ex.Message}"); }

            // Wake on new work or a finished call; otherwise check retry times every few seconds.
            try { await _signal.WaitAsync(TimeSpan.FromSeconds(3), ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>Starts every job that can run now. Returns jobs that failed without a call.</summary>
    private List<FaxJob> Dispatch(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var cfg = Cfg;
        var failed = new List<FaxJob>();
        lock (_gate)
        {
            foreach (var job in _jobs.Values.OrderBy(j => j.CreatedUtc).ThenBy(j => j.Order).ToList())
            {
                if (job.State != FaxJobState.Queued) continue;
                if (job.NextAttemptUtc is { } next && next > now) continue;
                if (cfg.SendInSequence && _jobs.Values.Any(o => o.BatchId == job.BatchId && o.Order < job.Order && !IsFinal(o.State)))
                    continue;

                var candidates = CandidateGateways(job, cfg);
                if (candidates.Count == 0)
                {
                    Finish(job, FaxJobState.Failed, new FaxResult(false, 0, TimeSpan.Zero, null, false,
                        job.ChosenGateway != null
                            ? $"The line '{job.ChosenGateway}' is not configured or is turned off."
                            : "No fax line is available for this number."));
                    failed.Add(job);
                    continue;
                }

                // After a failure, wait for a permitted line this job hasn't failed on (even if it is
                // busy right now) rather than redialling the failed one; once all have failed, any will do.
                var untried = candidates.Where(g => !job.TriedGateways.Contains(g.Name, StringComparer.OrdinalIgnoreCase)).ToList();
                var lease = _capacity.TryAcquire(job.TriedGateways.Count > 0 && untried.Count > 0 ? untried : candidates);
                if (lease == null) continue;   // all its lines are busy: wait, no attempt used

                job.AttemptGateway = lease.Gateway.Name;
                job.DialString = OutboundFaxRouter.DialString(job.Destination, lease.Gateway, cfg);
                job.Attempts++;
                job.State = FaxJobState.Dialing;
                SaveQuiet(job);
                _running[job.Id] = Task.Run(() => AttemptAsync(job, lease, ct));
            }
        }
        return failed;
    }

    /// <summary>Lines this job may use now, best first.</summary>
    internal static List<SipFaxGateway> CandidateGateways(FaxJob job, FaxConfig cfg)
    {
        IEnumerable<string> names;
        if (!string.IsNullOrWhiteSpace(job.ChosenGateway))
            names = job.AllowFallback
                ? new[] { job.ChosenGateway! }.Concat(job.Gateways.Where(g => !g.Equals(job.ChosenGateway, StringComparison.OrdinalIgnoreCase)))
                : new[] { job.ChosenGateway! };
        else
            names = job.Gateways;

        var list = names
            .Select(n => cfg.Gateways.FirstOrDefault(g => g.Enabled && g.Name.Equals(n, StringComparison.OrdinalIgnoreCase)))
            .OfType<SipFaxGateway>()
            .Distinct()
            .ToList();

        // After a failure, try lines this job hasn't failed on first (keeps the order otherwise).
        if (list.Count > 1 && job.TriedGateways.Count > 0)
            list = list.OrderBy(g => job.TriedGateways.Contains(g.Name, StringComparer.OrdinalIgnoreCase) ? 1 : 0).ToList();
        return list;
    }

    private async Task AttemptAsync(FaxJob job, GatewayCapacity.Lease lease, CancellationToken ct)
    {
        await RaiseChanged(job);
        _logger.Info($"Fax to {job.Destination}: attempt {job.Attempts} on {lease.Gateway.Name} (dialling {job.DialString})");

        FaxResult result;
        bool stopped = false;
        try
        {
            result = await _send(job, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            stopped = true;
            result = new FaxResult(false, 0, TimeSpan.Zero, null, true, "The relay stopped during the call.");
        }
        catch (Exception ex)
        {
            result = new FaxResult(false, 0, TimeSpan.Zero, null, true, ex.Message);
        }
        finally
        {
            lease.Dispose();
        }

        job.UsedGateway = lease.Gateway.Name;
        if (stopped)
        {
            // Not the fax's fault: run it again after the restart without using up an attempt.
            lock (_gate)
            {
                job.Attempts = Math.Max(0, job.Attempts - 1);
                job.State = FaxJobState.Queued;
                job.LastResult = result;
                _running.Remove(job.Id);
            }
            SaveQuiet(job);
            return;
        }

        var cfg = Cfg;
        if (result.Success)
        {
            _logger.Success($"Fax to {job.Destination} sent: {result.PagesSent} page(s) via {lease.Gateway.Name}" +
                            $"{(result.RemoteStationId is { Length: > 0 } r ? $" (remote {r})" : "")}");
            lock (_gate) { Finish(job, FaxJobState.Succeeded, result); _running.Remove(job.Id); }
        }
        else
        {
            bool retry = result.Retryable && job.Attempts < Math.Max(1, cfg.MaxAttempts);
            lock (_gate)
            {
                job.LastResult = result;
                if (!job.TriedGateways.Contains(lease.Gateway.Name, StringComparer.OrdinalIgnoreCase))
                    job.TriedGateways.Add(lease.Gateway.Name);
                if (retry)
                {
                    // Another permitted line that hasn't failed yet can be tried straight away.
                    bool otherLine = CandidateGateways(job, cfg).Any(g => !job.TriedGateways.Contains(g.Name, StringComparer.OrdinalIgnoreCase));
                    job.State = FaxJobState.Queued;
                    job.NextAttemptUtc = DateTime.UtcNow + (otherLine ? TimeSpan.FromSeconds(10) : TimeSpan.FromMinutes(Math.Max(1, cfg.RetryDelayMinutes)));
                }
                else Finish(job, FaxJobState.Failed, result);
                _running.Remove(job.Id);
            }
            if (retry)
                _logger.Warning($"Fax to {job.Destination} failed on {lease.Gateway.Name}: {result.Error}. " +
                                $"Retry {job.Attempts + 1} of {cfg.MaxAttempts} at {job.NextAttemptUtc!.Value.ToLocalTime():HH:mm:ss}.");
            else
                _logger.Error($"Fax to {job.Destination} FAILED after {job.Attempts} attempt(s): {result.Error}");
        }

        SaveQuiet(job);
        await RaiseChanged(job);
        if (IsFinal(job.State)) await FinishBatchIfDone(job.BatchId);
        _signal.Release();
    }

    private static void Finish(FaxJob job, FaxJobState state, FaxResult result)
    {
        job.State = state;
        job.LastResult = result;
        job.CompletedUtc = DateTime.UtcNow;
    }

    public static bool IsFinal(FaxJobState s) => s is FaxJobState.Succeeded or FaxJobState.Failed or FaxJobState.Cancelled;

    private async Task FinishBatchIfDone(string batchId)
    {
        List<FaxJob> batch;
        lock (_gate)
        {
            batch = _jobs.Values.Where(j => j.BatchId == batchId).OrderBy(j => j.Order).ToList();
            if (batch.Count == 0 || batch.Any(j => !IsFinal(j.State))) return;
            foreach (var j in batch) { _jobs.Remove(j.Id); _finishing[j.Id] = j; }
        }

        if (BatchCompleted != null)
        {
            try { await BatchCompleted(batch); }
            catch (Exception ex) { _logger.Warning($"Fax receipt: {ex.Message}"); }
        }
        foreach (var j in batch)
        {
            MoveToSent(j);
            lock (_gate) _finishing.Remove(j.Id);
        }
    }

    // ── Persistence ──────────────────────────────────────────────────────────

    private void LoadPending()
    {
        foreach (var file in Directory.EnumerateFiles(_queueDir, "*.json"))
        {
            try
            {
                var job = JsonSerializer.Deserialize<FaxJob>(File.ReadAllText(file));
                var tif = Path.ChangeExtension(file, ".tif");
                if (job == null || !File.Exists(tif)) { _logger.Warning($"Fax queue: skipped damaged job {Path.GetFileName(file)}"); continue; }
                job.Document = new FaxDocument { Tiff = File.ReadAllBytes(tif), PageCount = job.Pages };
                // A call in progress when the relay stopped is dialled again.
                if (job.State is FaxJobState.Dialing or FaxJobState.Sending) job.State = FaxJobState.Queued;
                lock (_gate) _jobs[job.Id] = job;
            }
            catch (Exception ex) { _logger.Warning($"Fax queue: can't read {Path.GetFileName(file)}: {ex.Message}"); }
        }

        int n;
        lock (_gate) n = _jobs.Count;
        if (n > 0) _logger.Info($"Fax queue: {n} fax(es) waiting from before the restart.");

        // Batches that finished but weren't moved (crash between the two steps).
        foreach (var batchId in Pending().Select(j => j.BatchId).Distinct().ToList())
            _ = FinishBatchIfDone(batchId);
    }

    private void SaveQuiet(FaxJob job)
    {
        try { Save(job); } catch (Exception ex) { _logger.Warning($"Fax queue: can't save job {job.Id}: {ex.Message}"); }
    }

    private void MoveToSent(FaxJob job)
    {
        try
        {
            var dir = Path.Combine(_sentDir, job.CreatedUtc.ToString("yyyy"), job.CreatedUtc.ToString("MM"));
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, job.Id + ".json"), JsonSerializer.Serialize(job, Json));
            var tif = Path.Combine(_queueDir, job.Id + ".tif");
            if (File.Exists(tif)) File.Move(tif, Path.Combine(dir, job.Id + ".tif"), overwrite: true);
            File.Delete(Path.Combine(_queueDir, job.Id + ".json"));
        }
        catch (Exception ex) { _logger.Warning($"Fax queue: can't archive job {job.Id}: {ex.Message}"); }
    }

    /// <summary>Deletes sent-fax records older than <paramref name="days"/> (0 = keep forever).</summary>
    public int PruneSent(int days)
    {
        if (days <= 0 || !Directory.Exists(_sentDir)) return 0;
        var cutoff = DateTime.UtcNow.AddDays(-days);
        int n = 0;
        foreach (var f in Directory.EnumerateFiles(_sentDir, "*.*", SearchOption.AllDirectories))
            if (File.GetLastWriteTimeUtc(f) < cutoff) { try { File.Delete(f); n++; } catch { } }
        return n;
    }

    private async Task RaiseChanged(FaxJob job)
    {
        if (JobChanged == null) return;
        try { await JobChanged(job); }
        catch (Exception ex) { _logger.Warning($"Fax log: {ex.Message}"); }
    }
}
