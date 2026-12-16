using System.Text.Json;
using System.Threading.Channels;

namespace TownSuite.CodeSigning.Service
{
    public record SigningJob(string Id, bool Detached, string[] Files, int Attempts = 0);

    /// <summary>
    /// The queue of signing jobs. It survives a restart because the disk is the record: a job is
    /// "{id}.job" beside its uploaded files, and it is finished once "{id}.signed" or "{id}.error"
    /// is there too. Whatever is unfinished when the service starts is queued again.
    /// A folder holds one job, and one service uses a work folder.
    /// </summary>
    public class SigningQueue : BackgroundService
    {
        // A job that takes the service down with it must not do so forever.
        private const int MaxAttempts = 3;

        private readonly Channel<(DirectoryInfo Folder, SigningJob Job)> _jobs =
            Channel.CreateUnbounded<(DirectoryInfo, SigningJob)>();

        private readonly ILogger _logger;
        private readonly Func<bool, ISigner> _createSigner;
        private readonly int _workers;
        private readonly string _workFolder;

        private long _completedCount;
        private long _failedCount;
        private long _lastActivityTicks;
        private int _inFlight;
        private volatile bool _running;

        /// <param name="createSigner">Given whether the job is detached, makes the signer for it.</param>
        public SigningQueue(Settings settings, ILogger logger, Func<bool, ISigner> createSigner, string? workFolder = null)
        {
            _logger = logger;
            _createSigner = createSigner;
            _workers = Queuing.MaxConcurrency(settings);
            _workFolder = workFolder ?? BatchedSigning.GetTempFolder();
        }

        /// <summary>Jobs waiting for a worker.</summary>
        public int QueueDepth => _jobs.Reader.Count;

        /// <summary>Jobs being signed now.</summary>
        public int InFlight => Volatile.Read(ref _inFlight);

        /// <summary>Jobs that ran to completion, including ones the signer refused.</summary>
        public long CompletedCount => Interlocked.Read(ref _completedCount);

        /// <summary>Jobs that threw or were given up on.</summary>
        public long FailedCount => Interlocked.Read(ref _failedCount);

        public bool IsWorkerRunning => _running;

        /// <summary>When a job last started, finished or arrived at an idle queue.</summary>
        public DateTimeOffset? LastActivityUtc
        {
            get
            {
                long ticks = Interlocked.Read(ref _lastActivityTicks);
                return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
            }
        }

        /// <summary>
        /// Records the job on disk, then queues it. Returns false if this job was already submitted.
        /// </summary>
        public bool Submit(DirectoryInfo folder, SigningJob job)
        {
            try
            {
                WriteAtomic(JobPath(folder, job.Id), JsonSerializer.Serialize(job), overwrite: false);
            }
            catch (IOException) when (IsSubmitted(folder, job.Id))
            {
                return false;
            }

            Enqueue(folder, job);
            return true;
        }

        public static bool IsSubmitted(DirectoryInfo folder, string id) => File.Exists(JobPath(folder, id));

        public static bool HasUnfinishedJob(DirectoryInfo folder) =>
            folder.GetFiles("*.job").Any(file => !IsFinished(folder, Path.GetFileNameWithoutExtension(file.Name)));

        public override Task StartAsync(CancellationToken cancellationToken)
        {
            // Hosted services start before the web server accepts requests, so no new job can slip in here.
            RequeueUnfinishedJobs();
            return base.StartAsync(cancellationToken);
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _running = true;
            try
            {
                await Task.WhenAll(Enumerable.Range(0, _workers).Select(_ => Task.Run(() => WorkAsync(stoppingToken))));
            }
            finally
            {
                _running = false;
            }
        }

        private void RequeueUnfinishedJobs()
        {
            var root = new DirectoryInfo(_workFolder);
            if (!root.Exists)
            {
                return;
            }

            var jobFiles = root.GetDirectories()
                .SelectMany(folder => folder.GetFiles("*.job"))
                .Where(file => !IsFinished(file.Directory!, Path.GetFileNameWithoutExtension(file.Name)))
                .OrderBy(file => file.LastWriteTimeUtc)
                .ToArray();
            foreach (var file in jobFiles)
            {
                string id = Path.GetFileNameWithoutExtension(file.Name);
                try
                {
                    var job = JsonSerializer.Deserialize<SigningJob>(File.ReadAllText(file.FullName))
                        ?? throw new JsonException("The job file is empty.");
                    Enqueue(file.Directory!, job);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Could not read signing job {JobFile}", file.FullName);
                    Fail(file.Directory!, id, "The signing service restarted and could not read this job again.");
                }
            }

            if (jobFiles.Length > 0)
            {
                _logger.LogInformation("Queued {Count} signing job(s) left unfinished by the last run", jobFiles.Length);
            }
        }

        private void Enqueue(DirectoryInfo folder, SigningJob job)
        {
            if (QueueDepth == 0 && InFlight == 0)
            {
                MarkActivity();
            }
            _jobs.Writer.TryWrite((folder, job));
        }

        private async Task WorkAsync(CancellationToken stoppingToken)
        {
            try
            {
                while (true)
                {
                    var (folder, job) = await _jobs.Reader.ReadAsync(stoppingToken);
                    await Queuing.Semaphore.WaitAsync(stoppingToken);
                    Interlocked.Increment(ref _inFlight);
                    MarkActivity();
                    try
                    {
                        await SignAsync(folder, job);
                        Interlocked.Increment(ref _completedCount);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to sign job {JobId}", job.Id);
                        Fail(folder, job.Id, ex.Message);
                    }
                    finally
                    {
                        MarkActivity();
                        Interlocked.Decrement(ref _inFlight);
                        Queuing.Semaphore.Release();
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Jobs still waiting are on disk; the next start queues them again.
            }
        }

        private async Task SignAsync(DirectoryInfo folder, SigningJob job)
        {
            if (job.Attempts >= MaxAttempts)
            {
                throw new InvalidOperationException(
                    $"The signing service stopped {job.Attempts} times while signing this job, so it was given up.");
            }

            job = job with { Attempts = job.Attempts + 1 };
            WriteAtomic(JobPath(folder, job.Id), JsonSerializer.Serialize(job), overwrite: true);

            // Signing changes files in place. Work on copies, so a stop halfway leaves the uploads whole,
            // and in a folder of this attempt's own, in case a signing tool outlived the last one.
            var attempt = folder.CreateSubdirectory($"attempt-{job.Attempts}");
            foreach (string file in job.Files)
            {
                File.Copy(Path.Combine(folder.FullName, file), Path.Combine(attempt.FullName, file), overwrite: true);
            }

            var (isSigned, message) = await _createSigner(job.Detached).SignAsync(attempt.FullName, job.Files);
            if (isSigned)
            {
                var results = attempt.GetFiles();
                foreach (var result in results)
                {
                    result.MoveTo(Path.Combine(folder.FullName, result.Name), overwrite: true);
                }
                WriteAtomic(ResultPath(folder, job.Id, "signed"), "true", overwrite: true);

                // A detached signature replaces the upload, which is not needed any more.
                foreach (string file in job.Files.Except(results.Select(r => r.Name)))
                {
                    TryDelete(() => File.Delete(Path.Combine(folder.FullName, file)));
                }
            }
            else
            {
                WriteAtomic(ResultPath(folder, job.Id, "error"), message, overwrite: true);
            }

            foreach (var leftover in folder.GetDirectories("attempt-*"))
            {
                TryDelete(() => leftover.Delete(true));
            }
        }

        private void Fail(DirectoryInfo folder, string id, string message)
        {
            Interlocked.Increment(ref _failedCount);
            try
            {
                WriteAtomic(ResultPath(folder, id, "error"), message, overwrite: true);
            }
            catch (Exception ex)
            {
                // The job stays unfinished, so the next start tries it again.
                _logger.LogError(ex, "Could not record the failure of signing job {JobId}", id);
            }
        }

        private void TryDelete(Action delete)
        {
            try
            {
                delete();
            }
            catch (Exception ex)
            {
                _logger.LogInformation("Failed to clean up, CleanerService will: {Message}", ex.Message);
            }
        }

        private void MarkActivity() => Interlocked.Exchange(ref _lastActivityTicks, DateTimeOffset.UtcNow.UtcTicks);

        private static string JobPath(DirectoryInfo folder, string id) => Path.Combine(folder.FullName, $"{id}.job");

        private static string ResultPath(DirectoryInfo folder, string id, string result) =>
            Path.Combine(folder.FullName, $"{id}.{result}");

        private static bool IsFinished(DirectoryInfo folder, string id) =>
            File.Exists(ResultPath(folder, id, "signed")) || File.Exists(ResultPath(folder, id, "error"));

        // A reader, or a start after a crash, sees the whole file or no file.
        private static void WriteAtomic(string path, string content, bool overwrite)
        {
            string temporary = $"{path}.{Guid.NewGuid():N}.tmp";
            using (var stream = new FileStream(temporary, FileMode.CreateNew))
            {
                stream.Write(System.Text.Encoding.UTF8.GetBytes(content));
                stream.Flush(flushToDisk: true);
            }
            try
            {
                File.Move(temporary, path, overwrite);
            }
            catch
            {
                File.Delete(temporary);
                throw;
            }
        }
    }
}
