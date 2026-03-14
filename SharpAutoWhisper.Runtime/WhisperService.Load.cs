using SharpAutoWhisper.Shared;
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Whisper.net;
using Whisper.net.LibraryLoader;

namespace SharpAutoWhisper.Runtime
{
    public partial class WhisperService
    {
        public string? LoadedModelPath { get; private set; } = null;
        public bool? LoadedOnGpu { get; private set; } = null;

        public async Task<string?> LoadWhisperModelAsync(string modelFilePath, bool useGpu = true, CancellationToken cancellationToken = default)
        {
            if (!File.Exists(modelFilePath))
            {
                await StaticLogger.LogAsync("Model file does not exist: " + modelFilePath);
                return null;
            }

            await this.stateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                string fullModelPath = Path.GetFullPath(modelFilePath);
                if (this.whisperFactory != null && string.Equals(this.LoadedModelPath, fullModelPath, StringComparison.OrdinalIgnoreCase))
                {
                    await StaticLogger.LogAsync($"Model is already loaded: {Path.GetFileName(fullModelPath)}").ConfigureAwait(false);
                    return this.LoadedModelPath;
                }

                await this.UnloadModelCoreAsync().ConfigureAwait(false);

                WhisperFactory? factory = await this.TryCreateFactoryAsync(fullModelPath, useGpu, cancellationToken).ConfigureAwait(false);
                if (factory == null)
                {
                    return null;
                }

                this.whisperFactory = factory;
                this.LoadedModelPath = fullModelPath;
                this.LoadedOnGpu = RuntimeOptions.LoadedLibrary == RuntimeLibrary.Cuda;
                this.RefreshWhisperModelPaths();

                string backend = RuntimeOptions.LoadedLibrary?.ToString() ?? "Unknown";
                await StaticLogger.LogAsync($"Loaded model '{Path.GetFileName(fullModelPath)}' with backend '{backend}'.").ConfigureAwait(false);

                return this.LoadedModelPath;
            }
            catch (OperationCanceledException)
            {
                await StaticLogger.LogAsync("Model loading was cancelled.").ConfigureAwait(false);
                throw;
            }
            catch (Exception ex)
            {
                await StaticLogger.LogAsync(ex, "Failed to load whisper model.").ConfigureAwait(false);
                return null;
            }
            finally
            {
                this.stateLock.Release();
            }
        }

        public async Task<bool?> UnloadModelAsync()
        {
            await this.stateLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (this.LoadedModelPath == null && this.whisperFactory == null)
                {
                    await StaticLogger.LogAsync("No model is currently loaded.").ConfigureAwait(false);
                    return null;
                }

                string? previousModel = this.LoadedModelPath;
                await this.UnloadModelCoreAsync().ConfigureAwait(false);
                await StaticLogger.LogAsync($"Unloaded model '{Path.GetFileName(previousModel)}'.").ConfigureAwait(false);
                return true;
            }
            finally
            {
                this.stateLock.Release();
            }
        }



        public async Task<Dictionary<string, string>> FentchAvailableModelBinariesAsync()
        {
            return await this.FetchAvailableModelBinariesAsync().ConfigureAwait(false);
        }

        public async Task<Dictionary<string, string>> FetchAvailableModelBinariesAsync(CancellationToken cancellationToken = default)
        {
            string modelsUrl = this.Settings.WhisperModelBinariesUrl;
            Dictionary<string, string> modelDownloadUrls = new(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, double?> sizeLookup = new(StringComparer.OrdinalIgnoreCase);

            try
            {
                using (HttpClient httpClient = new HttpClient())
                {
                    httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("SharpAutoWhisper/1.0");

                    string requestUrl = modelsUrl;
                    string? downloadBaseUrl = null;
                    if (TryBuildHuggingFaceApiUrl(modelsUrl, out string huggingFaceApiUrl, out string huggingFaceDownloadBaseUrl))
                    {
                        requestUrl = huggingFaceApiUrl;
                        downloadBaseUrl = huggingFaceDownloadBaseUrl;
                    }

                    using HttpResponseMessage response = await httpClient.GetAsync(requestUrl, cancellationToken).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();

                    await using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                    using JsonDocument document = await JsonDocument.ParseAsync(responseStream, cancellationToken: cancellationToken).ConfigureAwait(false);

                    if (document.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement item in document.RootElement.EnumerateArray())
                        {
                            string? filePath = item.TryGetProperty("path", out JsonElement pathElement) ? pathElement.GetString() : null;
                            string? type = item.TryGetProperty("type", out JsonElement typeElement) ? typeElement.GetString() : null;
                            if (string.IsNullOrWhiteSpace(filePath) || !filePath.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            if (!string.IsNullOrWhiteSpace(type) && !string.Equals(type, "file", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            string fileName = Path.GetFileName(filePath);
                            double? sizeInMb = item.TryGetProperty("size", out JsonElement sizeElement) && sizeElement.ValueKind == JsonValueKind.Number
                                ? Math.Round(sizeElement.GetDouble() / 1024d / 1024d, 1)
                                : null;
                            string downloadUrl = downloadBaseUrl != null
                                ? $"{downloadBaseUrl}{Uri.EscapeDataString(filePath).Replace("%2F", "/", StringComparison.Ordinal)}"
                                : filePath;

                            modelDownloadUrls[fileName] = downloadUrl;
                            sizeLookup[fileName] = sizeInMb;
                        }
                    }
                }

                if (modelDownloadUrls.Count == 0)
                {
                    (modelDownloadUrls, sizeLookup) = await this.FetchModelBinariesFromHtmlAsync(modelsUrl, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                await StaticLogger.LogAsync(ex, "Error fetching model binaries.").ConfigureAwait(false);
            }

            this.availableModelSizesInMb.Clear();
            foreach (KeyValuePair<string, double?> sizeEntry in sizeLookup)
            {
                this.availableModelSizesInMb[sizeEntry.Key] = sizeEntry.Value;
            }

            return modelDownloadUrls
                .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        }

        public async Task<string?> DownloadModelBinaryAsync(string modelBinaryDownloadUrl, string modelBinaryName, string? outputDirectory = null, IProgress<double>? progress = null, CancellationToken ct = default)
        {
            outputDirectory ??= this.GetPrimaryModelsDirectory();

            string modelDirectory = Path.Combine(outputDirectory, SanitizeDirectoryName(modelBinaryName));
            string fileName = TryGetDownloadFileName(modelBinaryDownloadUrl, modelBinaryName);
            string targetPath = Path.Combine(modelDirectory, fileName);
            string tempPath = targetPath + ".download";

            try
            {
                if (!Directory.Exists(modelDirectory))
                {
                    Directory.CreateDirectory(modelDirectory);
                }

                using HttpClient httpClient = new HttpClient();
                httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("SharpAutoWhisper/1.0");

                using HttpResponseMessage response = await httpClient.GetAsync(modelBinaryDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                long? totalBytes = response.Content.Headers.ContentLength;
                {
                    await using Stream downloadStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    await using FileStream fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

                    byte[] buffer = new byte[81920];
                    long bytesReadTotal = 0;
                    int bytesRead;

                    while ((bytesRead = await downloadStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                    {
                        await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), ct).ConfigureAwait(false);
                        bytesReadTotal += bytesRead;

                        if (totalBytes.HasValue && totalBytes.Value > 0)
                        {
                            progress?.Report((double) bytesReadTotal / totalBytes.Value);
                        }
                    }

                    await fileStream.FlushAsync(ct).ConfigureAwait(false);
                }

                if (File.Exists(targetPath))
                {
                    File.Delete(targetPath);
                }

                File.Move(tempPath, targetPath, true);
                progress?.Report(1d);

                this.RefreshWhisperModelPaths();
                await StaticLogger.LogAsync($"Downloaded model binary to '{targetPath}'.").ConfigureAwait(false);

                return targetPath;
            }
            catch (OperationCanceledException)
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }

                await StaticLogger.LogAsync("Model binary download was cancelled.").ConfigureAwait(false);
                throw;
            }
            catch (Exception ex)
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }

                await StaticLogger.LogAsync(ex, "Error downloading model binary.").ConfigureAwait(false);
                return null;
            }
        }

        private async Task<WhisperFactory?> TryCreateFactoryAsync(string modelFilePath, bool useGpu, CancellationToken cancellationToken)
        {
            if (useGpu)
            {
                string? cudaDiagnostic = GetCudaDiagnosticMessage();
                if (!string.IsNullOrWhiteSpace(cudaDiagnostic))
                {
                    await StaticLogger.LogAsync(cudaDiagnostic).ConfigureAwait(false);
                }

                try
                {
                    RuntimeOptions.RuntimeLibraryOrder = [RuntimeLibrary.Cuda, RuntimeLibrary.Cpu, RuntimeLibrary.CpuNoAvx];
                    WhisperFactory gpuFactory = await Task.Run(() => WhisperFactory.FromPath(modelFilePath, new WhisperFactoryOptions
                    {
                        UseGpu = true
                    }), cancellationToken).ConfigureAwait(false);

                    if (RuntimeOptions.LoadedLibrary == RuntimeLibrary.Cuda)
                    {
                        return gpuFactory;
                    }

                    gpuFactory.Dispose();
                    await StaticLogger.LogAsync("CUDA backend was requested, but it was not available. Falling back to CPU.").ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    await StaticLogger.LogAsync(ex, "CUDA backend failed. Falling back to CPU.").ConfigureAwait(false);
                }
            }

            RuntimeOptions.RuntimeLibraryOrder = [RuntimeLibrary.Cpu, RuntimeLibrary.CpuNoAvx];
            return await Task.Run(() => WhisperFactory.FromPath(modelFilePath, new WhisperFactoryOptions
            {
                UseGpu = false
            }), cancellationToken).ConfigureAwait(false);
        }

        private static string? GetCudaDiagnosticMessage()
        {
            string? nvcudaPath = TryFindFileOnPath("nvcuda.dll");
            string? cudaRuntime13Path = TryFindFileOnPath("cudart64_13.dll");
            string? cudaBlas13Path = TryFindFileOnPath("cublas64_13.dll");

            if (!string.IsNullOrWhiteSpace(nvcudaPath) && !string.IsNullOrWhiteSpace(cudaRuntime13Path) && !string.IsNullOrWhiteSpace(cudaBlas13Path))
            {
                return null;
            }

            string? cudaRuntime12Path = TryFindFileOnPath("cudart64_12.dll");
            string? cudaBlas12Path = TryFindFileOnPath("cublas64_12.dll");

            StringBuilder builder = new StringBuilder("CUDA prerequisites for Whisper.net.Runtime.Cuda.Windows 1.9.0 are incomplete.");
            builder.Append(" Required on PATH: nvcuda.dll, cudart64_13.dll and cublas64_13.dll (CUDA Toolkit >= 13.0.1).");

            if (string.IsNullOrWhiteSpace(nvcudaPath))
            {
                builder.Append(" nvcuda.dll was not found.");
            }

            if (string.IsNullOrWhiteSpace(cudaRuntime13Path) || string.IsNullOrWhiteSpace(cudaBlas13Path))
            {
                builder.Append(" CUDA 13 runtime DLLs were not found.");
            }

            if (!string.IsNullOrWhiteSpace(cudaRuntime12Path) || !string.IsNullOrWhiteSpace(cudaBlas12Path))
            {
                builder.Append(" CUDA 12 runtime DLLs were detected, but this package expects CUDA 13.");
            }

            return builder.ToString();
        }

        private static string? TryFindFileOnPath(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return null;
            }

            string? pathEnvironmentVariable = Environment.GetEnvironmentVariable("PATH");
            if (string.IsNullOrWhiteSpace(pathEnvironmentVariable))
            {
                return null;
            }

            foreach (string pathEntry in pathEnvironmentVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    string candidatePath = Path.Combine(pathEntry, fileName);
                    if (File.Exists(candidatePath))
                    {
                        return candidatePath;
                    }
                }
                catch
                {
                }
            }

            return null;
        }

        private async Task UnloadModelCoreAsync()
        {
            if (this.whisperFactory != null)
            {
                WhisperFactory factory = this.whisperFactory;
                this.whisperFactory = null;
                await Task.Run(factory.Dispose).ConfigureAwait(false);
            }

            this.LoadedModelPath = null;
            this.LoadedOnGpu = null;

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        private async Task<(Dictionary<string, string> ModelUrls, Dictionary<string, double?> SizeLookup)> FetchModelBinariesFromHtmlAsync(string modelsUrl, CancellationToken cancellationToken)
        {
            Dictionary<string, string> result = new(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, double?> sizeLookup = new(StringComparer.OrdinalIgnoreCase);

            using HttpClient httpClient = new HttpClient();
            httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("SharpAutoWhisper/1.0");

            string html = await httpClient.GetStringAsync(modelsUrl, cancellationToken).ConfigureAwait(false);
            Regex regex = new Regex("href=\"/(?<repo>[^\"]+?)/resolve/(?<revision>[^\"]+?)/(?<path>[^\"?]+\\.bin)(?:\\?download=true)?\"[^>]*>(?<name>[^<]+)</a>(?:(?!</li>).)*?(?<size>[0-9]+(?:\\.[0-9]+)?)\\s*(?<unit>KB|MB|GB)", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.Singleline);

            foreach (Match match in regex.Matches(html))
            {
                string filePath = Uri.UnescapeDataString(match.Groups["path"].Value);
                string fileName = Path.GetFileName(filePath);
                string repo = match.Groups["repo"].Value;
                string revision = match.Groups["revision"].Value;
                result[fileName] = $"https://huggingface.co/{repo}/resolve/{revision}/{filePath}";

                if (match.Groups["size"].Success && match.Groups["unit"].Success && double.TryParse(match.Groups["size"].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsedSize))
                {
                    sizeLookup[fileName] = match.Groups["unit"].Value.ToUpperInvariant() switch
                    {
                        "GB" => Math.Round(parsedSize * 1024d, 1),
                        "KB" => Math.Round(parsedSize / 1024d, 1),
                        _ => Math.Round(parsedSize, 1)
                    };
                }
            }

            return (result, sizeLookup);
        }

        private static bool TryBuildHuggingFaceApiUrl(string modelsUrl, out string apiUrl, out string downloadBaseUrl)
        {
            apiUrl = string.Empty;
            downloadBaseUrl = string.Empty;

            if (!Uri.TryCreate(modelsUrl, UriKind.Absolute, out Uri? uri) || !uri.Host.Contains("huggingface.co", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string[] segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length < 2)
            {
                return false;
            }

            string owner = segments[0];
            string repo = segments[1];
            string revision = "main";

            if (segments.Length >= 4 &&
                (string.Equals(segments[2], "tree", StringComparison.OrdinalIgnoreCase)
                || string.Equals(segments[2], "blob", StringComparison.OrdinalIgnoreCase)
                || string.Equals(segments[2], "resolve", StringComparison.OrdinalIgnoreCase)))
            {
                revision = Uri.UnescapeDataString(segments[3]);
            }

            apiUrl = $"https://huggingface.co/api/models/{owner}/{repo}/tree/{revision}";
            downloadBaseUrl = $"https://huggingface.co/{owner}/{repo}/resolve/{revision}/";
            return true;
        }

        private static string TryGetDownloadFileName(string modelBinaryDownloadUrl, string modelBinaryName)
        {
            if (Uri.TryCreate(modelBinaryDownloadUrl, UriKind.Absolute, out Uri? uri))
            {
                string fileName = Path.GetFileName(uri.LocalPath);
                if (!string.IsNullOrWhiteSpace(fileName) && fileName.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
                {
                    return fileName;
                }
            }

            string sanitizedName = modelBinaryName.Trim();
            return sanitizedName.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)
                ? sanitizedName
                : $"{sanitizedName}.bin";
        }

        private static string SanitizeDirectoryName(string value)
        {
            char[] invalidChars = Path.GetInvalidFileNameChars();
            StringBuilder builder = new StringBuilder(value.Length);

            foreach (char c in value)
            {
                builder.Append(invalidChars.Contains(c) ? '_' : c);
            }

            return builder.ToString().Trim().TrimEnd('.');
        }
    }
}
