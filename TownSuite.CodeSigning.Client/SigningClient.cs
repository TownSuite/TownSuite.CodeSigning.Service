using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TownSuite.CodeSigning.Client
{
    internal class SigningClient
    {
        private readonly HttpClient _client;
        private readonly string _url;
        private readonly SemaphoreSlim semaphore = new SemaphoreSlim(4, 4);
        private string batchId;
        public SigningClient(HttpClient client, string baseUrl)
        {
            _client = client;
            _url = baseUrl;
        }

        private List<(string Id, string FilePath)> TrackedFiles = new();
        private bool batchDetached = false;


        public async Task<(string FailedFile, string Message)[]> UploadFiles(bool quickFail, bool ignoreFailures,
            string[] filepaths, bool detached = false)
        {
            var failedUploads = new List<(string FailedFile, string Message)>();

            if (filepaths == null || filepaths.Length == 0)
            {
                Console.WriteLine("UploadFiles called with empty file list.");
                return failedUploads.ToArray();
            }

            batchId = Guid.NewGuid().ToString();

            var urk = new Uri(_url);
            string url = $"{urk.Scheme}://{urk.Host}:{urk.Port}/sign/batch";
            string firstFile = filepaths.First();
            string lastFile = filepaths.Last();
            var tasks = new List<Task>();

            batchDetached = detached;
            foreach (string filepath in filepaths)
            {
                bool failures = false;
                try
                {
                    var isHealthy = await HealthCheck();
                    if (!isHealthy)
                    {
                        failedUploads.Add((filepath, "health check failed"));
                        continue;
                    }


                    // if this is the last file add the X-BatchReady header
                    if (lastFile == filepath)
                    {
                        await Task.WhenAll(tasks);
                        var request = new HttpRequestMessage(HttpMethod.Post, url);
                        request.Headers.Add("X-BatchId", batchId);
                        request.Headers.Add("X-BatchReady", "true");
                        if (detached) request.Headers.Add("X-Detached", "true");
                        await SendRequest(quickFail, ignoreFailures, failedUploads, filepath, request);
                    }
                    else if (firstFile == filepath)
                    {
                        var request = new HttpRequestMessage(HttpMethod.Post, url);
                        request.Headers.Add("X-BatchId", batchId);
                        if (detached) request.Headers.Add("X-Detached", "true");
                        await SendRequest(quickFail, ignoreFailures, failedUploads, filepath, request);
                    }
                    else if (lastFile != filepath)
                    {
                        var request = new HttpRequestMessage(HttpMethod.Post, url);
                        request.Headers.Add("X-BatchId", batchId);
                        if (detached) request.Headers.Add("X-Detached", "true");
                        // if this is not the first or last file, we can send it in parallel
                        tasks.Add(SendRequest(quickFail, ignoreFailures, failedUploads, filepath, request));
                    }

                }
                catch (Exception)
                {
                    Console.WriteLine($"Failed to sign file: {filepath}");
                    throw;
                }

            }

            return failedUploads.ToArray();
        }

        private static void AddFileExtensionHeader(HttpRequestMessage request, string filepath)
        {
            string extension = Path.GetExtension(filepath);
            if (!string.IsNullOrEmpty(extension))
            {
                request.Headers.Add("X-FileExtension", extension);
            }
        }

        private async Task SendRequest(bool quickFail, bool ignoreFailures, List<(string FailedFile, string Message)> failedUploads, string filepath, HttpRequestMessage request)
        {
            try
            {
                await semaphore.WaitAsync();
                AddFileExtensionHeader(request, filepath);
                using var fs = File.OpenRead(filepath);
                request.Content = new StreamContent(fs);
                Console.WriteLine($"Uploading file: {filepath}");
                var response = await _client.SendAsync(request);
                fs.Close();
                if (response.IsSuccessStatusCode)
                {
                    string id = await response.Content.ReadAsStringAsync();
                    TrackedFiles.Add((id.Replace("\"", ""), filepath));
                }
                else
                {
                    var failedOutput = await response.Content.ReadAsStringAsync();
                    failedUploads.Add((filepath, failedOutput));

                    if (quickFail && !ignoreFailures)
                    {
                        Console.WriteLine("Quick fail");
                        Console.WriteLine($"Failed to sign file: {filepath}");
                        Console.WriteLine(failedOutput);
                        Environment.Exit(-1);
                    }
                }
            }
            finally
            {
                semaphore.Release();
            }
        }

        public async Task<(string FailedFile, string Message)[]> DownloadSignedFiles(bool quickFail, bool ignoreFailures,
            int batchTimeoutInSeconds)
        {
            var startTime = DateTime.UtcNow;
            var failedUploads = new List<(string FailedFile, string Message)>();

            int count = 0;
            while ((DateTime.UtcNow - startTime).TotalSeconds < batchTimeoutInSeconds
                && TrackedFiles.Any())
            {
                var results = await DownloadSignedFiles_Internal(quickFail, ignoreFailures, count % 60 == 0);
                failedUploads.AddRange(results.Failures);

                // Remove successfully processed files from TrackedFiles
                foreach (var file in results.GoodFiles)
                {
                    TrackedFiles.Remove(file);
                }
                foreach (var file in results.Failures)
                {
                    var tracked = TrackedFiles.FirstOrDefault(x => x.FilePath == file.FailedFile);
                    if (tracked.FilePath is not null) TrackedFiles.Remove(tracked);
                }
                await Task.Delay(1000);
                count++;
            }

            foreach (var file in TrackedFiles.ToArray())
            {
                string message = $"Timed out after {batchTimeoutInSeconds} seconds waiting for the signing service to return a signed file.";
                failedUploads.Add((file.FilePath, message));
                Console.WriteLine($"Timed out waiting for: {file.FilePath}");
            }
            TrackedFiles.Clear();

            return failedUploads.ToArray();
        }

        public async Task<((string FailedFile, string Message)[] Failures, (string Id, string FilePath)[] GoodFiles)>
            DownloadSignedFiles_Internal(bool quickFail, bool ignoreFailures, bool showPollingMessage)
        {
            var urk = new Uri(_url);
            string url = $"{urk.Scheme}://{urk.Host}:{urk.Port}/sign/batch";
            var goodFiles = new List<(string Id, string FilePath)>();
            var failedUploads = new List<(string FailedFile, string Message)>();

            foreach (var file in TrackedFiles)
            {
                string pollUrl = $"{url}?id={file.Id}";
                if (showPollingMessage)
                {
                    Console.WriteLine($"Polling download for file {file.FilePath}");
                }

                var request = new HttpRequestMessage(HttpMethod.Get, pollUrl);
                request.Headers.Add("X-BatchId", batchId);
                if (batchDetached) request.Headers.Add("X-Detached", "true");

                var response = await _client.SendAsync(request);
                if (response.IsSuccessStatusCode)
                {
                    await using var resultStream = await response.Content.ReadAsStreamAsync();
                    if (batchDetached)
                    {
                        var sigPath = file.FilePath + ".sig";
                        await using (var sigStream = File.Create(sigPath))
                        {
                            await resultStream.CopyToAsync(sigStream);
                        }

                        // Verify the service actually returned a signature before treating this
                        // as success - catches cases like signing silently failing but still
                        // returning a 200 with empty/corrupt content.
                        if (FileHelpers.HasValidDetachedSignature(file.FilePath, sigPath))
                        {
                            goodFiles.Add(file);
                            Console.WriteLine($"Detached signature saved: {sigPath}");
                        }
                        else
                        {
                            const string message = "Downloaded detached signature is missing or invalid.";
                            failedUploads.Add((file.FilePath, message));
                            Console.WriteLine($"Verification failed for: {file.FilePath}");
                            Console.WriteLine(message);

                            if (quickFail && !ignoreFailures)
                            {
                                Console.WriteLine("Quick fail");
                                Console.WriteLine($"Failed to sign file: {file.FilePath}");
                                Console.WriteLine(message);
                                Environment.Exit(-1);
                            }
                        }
                    }
                    else
                    {
                        // Create, not OpenWrite: a shorter download must not keep the end of the file it replaces.
                        await using (var fileStream = File.Create(file.FilePath))
                        {
                            await resultStream.CopyToAsync(fileStream);
                        }

                        if (FileHelpers.HasEmbeddedDigitalSignature(file.FilePath))
                        {
                            goodFiles.Add(file);
                            Console.WriteLine($"Signed file: {file.FilePath}");
                        }
                        else
                        {
                            const string message = "Downloaded file has no digital signature that matches it.";
                            failedUploads.Add((file.FilePath, message));
                            Console.WriteLine($"Verification failed for: {file.FilePath}");
                            Console.WriteLine(message);

                            if (quickFail && !ignoreFailures)
                            {
                                Console.WriteLine("Quick fail");
                                Console.WriteLine($"Failed to sign file: {file.FilePath}");
                                Console.WriteLine(message);
                                Environment.Exit(-1);
                            }
                        }
                    }
                }
                else if ((int)response.StatusCode == 425)
                {
                    // not yet processed
                    continue;
                }
                else
                {
                    var failedOutput = await response.Content.ReadAsStringAsync();
                    failedUploads.Add((file.FilePath, failedOutput));

                    if (quickFail && !ignoreFailures)
                    {
                        Console.WriteLine("Quick fail");
                        Console.WriteLine($"Failed to sign file: {file.FilePath}");
                        Console.WriteLine(failedOutput);
                        Environment.Exit(-1);
                    }
                }
            }

            return (failedUploads.ToArray(), goodFiles.ToArray());
        }

        public async Task<bool> HealthCheck()
        {
            try
            {
                var urk = new Uri(_url);
                string healthCheckUrl = $"{urk.Scheme}://{urk.Host}:{urk.Port}/healthz";

                var response = await _client.GetAsync(healthCheckUrl);
                if (response.IsSuccessStatusCode)
                {
                    return true;
                }
                else
                {
                    Console.WriteLine("Health check failed");
                    var failedOutput = await response.Content.ReadAsStringAsync();
                    Console.WriteLine(failedOutput);
                    return false;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("Health check failed" + ex.Message);
                return false;
            }

        }
    }
}
