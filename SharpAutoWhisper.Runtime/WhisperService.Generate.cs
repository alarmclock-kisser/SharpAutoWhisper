using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using SharpAutoWhisper.Media;
using SharpAutoWhisper.Shared;
using Whisper.net;
using Whisper.net.LibraryLoader;

namespace SharpAutoWhisper.Runtime
{
    public partial class WhisperService
    {
        private sealed class TranscriptionMergeState
        {
            private readonly Queue<string> recentNormalizedSegments;
            private string[] lastEmittedTokens = Array.Empty<string>();

            public TranscriptionMergeState(int recentWindowSize)
            {
                this.recentNormalizedSegments = new Queue<string>(Math.Max(recentWindowSize, 1));
            }

            public string Merge(string text, int minimumOverlapWords)
            {
                string normalizedText = NormalizeTranscriptionText(text);
                if (string.IsNullOrWhiteSpace(normalizedText))
                {
                    return string.Empty;
                }

                if (this.recentNormalizedSegments.Any(previous => string.Equals(previous, normalizedText, StringComparison.Ordinal)))
                {
                    return string.Empty;
                }

                string[] currentTokens = TokenizeNormalizedText(normalizedText);
                if (currentTokens.Length == 0)
                {
                    return string.Empty;
                }

                string mergedText = TrimLeadingOverlap(text, currentTokens, this.lastEmittedTokens, minimumOverlapWords);
                string mergedNormalizedText = NormalizeTranscriptionText(mergedText);
                if (string.IsNullOrWhiteSpace(mergedNormalizedText))
                {
                    return string.Empty;
                }

                string[] mergedTokens = TokenizeNormalizedText(mergedNormalizedText);
                if (mergedTokens.Length == 0 || this.recentNormalizedSegments.Any(previous => string.Equals(previous, mergedNormalizedText, StringComparison.Ordinal)))
                {
                    return string.Empty;
                }

                this.lastEmittedTokens = mergedTokens;
                this.recentNormalizedSegments.Enqueue(mergedNormalizedText);
                while (this.recentNormalizedSegments.Count > 8)
                {
                    this.recentNormalizedSegments.Dequeue();
                }

                return mergedText;
            }
        }

        public async IAsyncEnumerable<string> TranscribeAsync(string audioFilePath, string language = "auto", bool addSpeakers = false, IProgress<double>? progress = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (!File.Exists(audioFilePath))
            {
                await StaticLogger.LogAsync($"Audio file does not exist: {audioFilePath}").ConfigureAwait(false);
                yield break;
            }

            await this.stateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (this.whisperFactory == null || string.IsNullOrWhiteSpace(this.LoadedModelPath))
                {
                    await StaticLogger.LogAsync("No model is currently loaded.").ConfigureAwait(false);
                    yield break;
                }

                await foreach (string segment in this.TranscribeAudioFileSegmentsAsync(audioFilePath, language, addSpeakers, progress, cancellationToken).ConfigureAwait(false))
                {
                    yield return segment;
                }
            }
            finally
            {
                this.stateLock.Release();
            }
        }

        public async Task<string?> TranscribeAsync(AudioObj audio, string language = "auto", bool addSpeakers = false, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        {
            if (audio == null)
            {
                return null;
            }

            StringBuilder builder = new StringBuilder();

            await foreach (string segment in this.TranscribeAudioAsync(audio, language, addSpeakers, progress, cancellationToken).ConfigureAwait(false))
            {
                if (builder.Length > 0)
                {
                    builder.AppendLine();
                }

                builder.Append(segment);
            }

            return builder.Length > 0 ? builder.ToString() : null;
        }

        public async Task<string?> TranscribeToTextAsync(string audioFilePath, string language = "auto", bool addSpeakers = false, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        {
            if (!File.Exists(audioFilePath))
            {
                await StaticLogger.LogAsync($"Audio file does not exist: {audioFilePath}").ConfigureAwait(false);
                return null;
            }

            await this.stateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (this.whisperFactory == null || string.IsNullOrWhiteSpace(this.LoadedModelPath))
                {
                    await StaticLogger.LogAsync("No model is currently loaded.").ConfigureAwait(false);
                    return null;
                }

                string loadedModelPath = this.LoadedModelPath;
                bool requestedGpu = this.LoadedOnGpu ?? false;

                try
                {
                    return await this.TranscribeAudioFileToTextCoreAsync(audioFilePath, language, addSpeakers, progress, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    await StaticLogger.LogAsync(ex, "Transcription failed. Clearing temporary inference resources.").ConfigureAwait(false);

                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();

                    await StaticLogger.LogAsync("Reloading the model as a last resort and retrying once.").ConfigureAwait(false);
                    await this.UnloadModelCoreAsync().ConfigureAwait(false);

                    WhisperFactory? reloadedFactory = await this.TryCreateFactoryAsync(loadedModelPath, requestedGpu, cancellationToken).ConfigureAwait(false);
                    if (reloadedFactory == null)
                    {
                        return null;
                    }

                    this.whisperFactory = reloadedFactory;
                    this.LoadedModelPath = loadedModelPath;
                    this.LoadedOnGpu = RuntimeOptions.LoadedLibrary == Whisper.net.LibraryLoader.RuntimeLibrary.Cuda;

                    return await this.TranscribeAudioFileToTextCoreAsync(audioFilePath, language, addSpeakers, progress, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                this.stateLock.Release();
            }
        }

        private async IAsyncEnumerable<string> TranscribeAudioAsync(AudioObj audio, string language, bool addSpeakers, IProgress<double>? progress, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await this.stateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (this.whisperFactory == null || string.IsNullOrWhiteSpace(this.LoadedModelPath))
                {
                    await StaticLogger.LogAsync("No model is currently loaded.").ConfigureAwait(false);
                    yield break;
                }

                using AudioObj preparedAudio = await this.PrepareAudioAsync(audio, cancellationToken).ConfigureAwait(false);
                await foreach (string segment in this.TranscribePreparedAudioSegmentsAsync(preparedAudio, language, addSpeakers, progress, cancellationToken).ConfigureAwait(false))
                {
                    yield return segment;
                }
            }
            finally
            {
                this.stateLock.Release();
            }
        }

        private async Task<string?> TranscribeWithRetryAsync(AudioObj audio, string language, bool addSpeakers, IProgress<double>? progress, CancellationToken cancellationToken)
        {
            await this.stateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (this.whisperFactory == null || string.IsNullOrWhiteSpace(this.LoadedModelPath))
                {
                    await StaticLogger.LogAsync("No model is currently loaded.").ConfigureAwait(false);
                    return null;
                }

                using AudioObj preparedAudio = await this.PrepareAudioAsync(audio, cancellationToken).ConfigureAwait(false);
                string loadedModelPath = this.LoadedModelPath;
                bool requestedGpu = this.LoadedOnGpu ?? false;

                try
                {
                    return await this.TranscribePreparedAudioCoreAsync(preparedAudio, language, addSpeakers, progress, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    await StaticLogger.LogAsync(ex, "Transcription failed. Clearing temporary inference resources.").ConfigureAwait(false);

                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();

                    await StaticLogger.LogAsync("Reloading the model as a last resort and retrying once.").ConfigureAwait(false);
                    await this.UnloadModelCoreAsync().ConfigureAwait(false);

                    WhisperFactory? reloadedFactory = await this.TryCreateFactoryAsync(loadedModelPath, requestedGpu, cancellationToken).ConfigureAwait(false);
                    if (reloadedFactory == null)
                    {
                        return null;
                    }

                    this.whisperFactory = reloadedFactory;
                    this.LoadedModelPath = loadedModelPath;
                    this.LoadedOnGpu = RuntimeOptions.LoadedLibrary == Whisper.net.LibraryLoader.RuntimeLibrary.Cuda;

                    return await this.TranscribePreparedAudioCoreAsync(preparedAudio, language, addSpeakers, progress, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                this.stateLock.Release();
            }
        }

        private async Task<string?> TranscribePreparedAudioCoreAsync(AudioObj preparedAudio, string language, bool addSpeakers, IProgress<double>? progress, CancellationToken cancellationToken)
        {
            StringBuilder builder = new StringBuilder();

            await foreach (string formattedText in this.TranscribePreparedAudioSegmentsAsync(preparedAudio, language, addSpeakers, progress, cancellationToken).ConfigureAwait(false))
            {
                if (!string.IsNullOrWhiteSpace(formattedText))
                {
                    if (builder.Length > 0)
                    {
                        builder.AppendLine();
                    }

                    builder.Append(formattedText);
                }
            }

            return builder.Length > 0 ? builder.ToString() : null;
        }

        private async Task<string?> TranscribeAudioFileToTextCoreAsync(string audioFilePath, string language, bool addSpeakers, IProgress<double>? progress, CancellationToken cancellationToken)
        {
            StringBuilder builder = new StringBuilder();

            await foreach (string formattedText in this.TranscribeAudioFileSegmentsAsync(audioFilePath, language, addSpeakers, progress, cancellationToken).ConfigureAwait(false))
            {
                if (!string.IsNullOrWhiteSpace(formattedText))
                {
                    if (builder.Length > 0)
                    {
                        builder.AppendLine();
                    }

                    builder.Append(formattedText);
                }
            }

            return builder.Length > 0 ? builder.ToString() : null;
        }

        private WhisperProcessor CreateProcessor(string language, Action<double>? progressHandler = null)
        {
            WhisperProcessorBuilder builder = this.whisperFactory!.CreateBuilder()
                .WithNoContext()
                .WithProgressHandler(progressValue => progressHandler?.Invoke(progressValue / 100d));

            if (string.IsNullOrWhiteSpace(language) || string.Equals(language, "auto", StringComparison.OrdinalIgnoreCase))
            {
                builder.WithLanguageDetection();
            }
            else
            {
                builder.WithLanguage(language);
            }

            return builder.Build();
        }

        private async IAsyncEnumerable<string> TranscribePreparedAudioSegmentsAsync(AudioObj preparedAudio, string language, bool addSpeakers, IProgress<double>? progress, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            int samplesPerSecond = preparedAudio.SampleRate * preparedAudio.Channels;
            if (samplesPerSecond <= 0 || preparedAudio.Length <= 0)
            {
                yield break;
            }

            (int chunkDurationSeconds, int overlapDurationSeconds, int minimumOverlapWords) = this.GetChunkingOptions();

            int chunkSampleCount = Math.Min(preparedAudio.Length, samplesPerSecond * chunkDurationSeconds);
            int overlapSampleCount = Math.Min(chunkSampleCount / 10, samplesPerSecond * overlapDurationSeconds);
            int stepSampleCount = Math.Max(chunkSampleCount - overlapSampleCount, samplesPerSecond);
            int totalSampleCount = preparedAudio.Length;

            if (totalSampleCount > chunkSampleCount)
            {
                int chunkCount = 1 + (int) Math.Ceiling((double) Math.Max(totalSampleCount - chunkSampleCount, 0) / stepSampleCount);
                await StaticLogger.LogAsync($"Transcribing prepared audio in {chunkCount} chunks.").ConfigureAwait(false);
            }

            bool diarizationLogged = false;
            TranscriptionMergeState mergeState = new(8);

            for (int chunkStart = 0; chunkStart < totalSampleCount; chunkStart += stepSampleCount)
            {
                cancellationToken.ThrowIfCancellationRequested();

                int chunkLength = Math.Min(chunkSampleCount, totalSampleCount - chunkStart);
                float[] chunkData = new float[chunkLength];
                Array.Copy(preparedAudio.Data, chunkStart, chunkData, 0, chunkLength);

                using WhisperProcessor processor = this.CreateProcessor(language, chunkProgress =>
                {
                    if (progress == null)
                    {
                        return;
                    }

                    double overallProgress = ((double) chunkStart + (chunkLength * Math.Clamp(chunkProgress, 0d, 1d))) / totalSampleCount;
                    progress.Report(Math.Min(overallProgress, 1d));
                });

                await foreach (SegmentData segment in processor.ProcessAsync(chunkData, cancellationToken).ConfigureAwait(false))
                {
                    string formattedText = await this.FormatSegmentAsync(segment, addSpeakers, diarizationLogged).ConfigureAwait(false);
                    if (addSpeakers && !diarizationLogged && !string.IsNullOrWhiteSpace(formattedText))
                    {
                        diarizationLogged = true;
                    }

                    processor.Return(segment);

                    string mergedText = mergeState.Merge(formattedText, minimumOverlapWords);
                    if (string.IsNullOrWhiteSpace(mergedText))
                    {
                        continue;
                    }

                    yield return mergedText;
                }

                progress?.Report(Math.Min((double) (chunkStart + chunkLength) / totalSampleCount, 1d));

                if (chunkStart + chunkLength >= totalSampleCount)
                {
                    break;
                }
            }

            progress?.Report(1d);
        }

        private async IAsyncEnumerable<string> TranscribeAudioFileSegmentsAsync(string audioFilePath, string language, bool addSpeakers, IProgress<double>? progress, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            (int chunkDurationSeconds, int overlapDurationSeconds, int minimumOverlapWords) = this.GetChunkingOptions();
            await StaticLogger.LogAsync($"Streaming transcription using {chunkDurationSeconds}s chunks with {overlapDurationSeconds}s overlap on backend '{this.LoadedRuntimeLibrary?.ToString() ?? "Unknown"}'.").ConfigureAwait(false);

            bool diarizationLogged = false;
            TranscriptionMergeState mergeState = new(8);

            await foreach (AudioObj.PreparedChunk chunk in AudioObj.StreamPreparedChunksAsync(audioFilePath, 16000, 1, chunkDurationSeconds, overlapDurationSeconds, cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    using WhisperProcessor processor = this.CreateProcessor(language, chunkProgress =>
                    {
                        if (progress == null)
                        {
                            return;
                        }

                        double overallProgress = ((double) chunk.StartSample + (chunk.Length * Math.Clamp(chunkProgress, 0d, 1d))) / Math.Max(chunk.TotalSamples, 1L);
                        progress.Report(Math.Min(overallProgress, 1d));
                    });

                    await foreach (SegmentData segment in processor.ProcessAsync(chunk.Data, cancellationToken).ConfigureAwait(false))
                    {
                        string formattedText = await this.FormatSegmentAsync(segment, addSpeakers, diarizationLogged).ConfigureAwait(false);
                        if (addSpeakers && !diarizationLogged && !string.IsNullOrWhiteSpace(formattedText))
                        {
                            diarizationLogged = true;
                        }

                        processor.Return(segment);

                        string mergedText = mergeState.Merge(formattedText, minimumOverlapWords);
                        if (string.IsNullOrWhiteSpace(mergedText))
                        {
                            continue;
                        }

                        yield return mergedText;
                    }

                    progress?.Report(Math.Min((double) (chunk.StartSample + chunk.Length) / Math.Max(chunk.TotalSamples, 1L), 1d));
                }
                finally
                {
                    chunk.Dispose();
                }
            }

            progress?.Report(1d);
        }

        private (int ChunkDurationSeconds, int OverlapDurationSeconds, int MinimumOverlapWords) GetChunkingOptions()
        {
            return this.LoadedRuntimeLibrary == RuntimeLibrary.Cuda
                ? (10, 1, 3)
                : (20, 2, 4);
        }

        private static string NormalizeTranscriptionText(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return string.Empty;
            }

            StringBuilder builder = new StringBuilder(value.Length);
            bool previousWasWhitespace = false;

            foreach (char c in value)
            {
                if (char.IsLetterOrDigit(c) || c == '\'' || c == '-')
                {
                    builder.Append(char.ToLowerInvariant(c));
                    previousWasWhitespace = false;
                }
                else if (char.IsWhiteSpace(c) && !previousWasWhitespace)
                {
                    builder.Append(' ');
                    previousWasWhitespace = true;
                }
            }

            return builder.ToString().Trim();
        }

        private static string[] TokenizeNormalizedText(string normalizedText)
        {
            return string.IsNullOrWhiteSpace(normalizedText)
                ? Array.Empty<string>()
                : normalizedText.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        private static string TrimLeadingOverlap(string originalText, IReadOnlyList<string> currentTokens, IReadOnlyList<string> previousTokens, int minimumOverlapWords)
        {
            if (string.IsNullOrWhiteSpace(originalText) || currentTokens.Count == 0 || previousTokens.Count == 0)
            {
                return originalText.Trim();
            }

            int maxOverlap = Math.Min(currentTokens.Count, previousTokens.Count);
            for (int overlap = maxOverlap; overlap >= minimumOverlapWords; overlap--)
            {
                bool matches = true;
                for (int i = 0; i < overlap; i++)
                {
                    if (!string.Equals(previousTokens[previousTokens.Count - overlap + i], currentTokens[i], StringComparison.Ordinal))
                    {
                        matches = false;
                        break;
                    }
                }

                if (matches)
                {
                    string[] originalWords = originalText.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (overlap >= originalWords.Length)
                    {
                        return string.Empty;
                    }

                    return string.Join(' ', originalWords.Skip(overlap)).Trim();
                }
            }

            return originalText.Trim();
        }

        private async Task<AudioObj?> LoadAudioAsync(string audioFilePath, CancellationToken cancellationToken)
        {
            if (!File.Exists(audioFilePath))
            {
                await StaticLogger.LogAsync($"Audio file does not exist: {audioFilePath}").ConfigureAwait(false);
                return null;
            }

            try
            {
                AudioObj audio = await Task.Run(() => new AudioObj(audioFilePath), cancellationToken).ConfigureAwait(false);
                if (audio.Length <= 0)
                {
                    audio.Dispose();
                    await StaticLogger.LogAsync($"Audio file could not be loaded: {audioFilePath}").ConfigureAwait(false);
                    return null;
                }

                await StaticLogger.LogAsync($"Audio file loaded: {audioFilePath} | Duration: {audio.Duration:hh\\:mm\\:ss} | SampleRate: {audio.SampleRate} Hz | Channels: {audio.Channels}").ConfigureAwait(false);
                return audio;
            }
            catch (Exception ex)
            {
                await StaticLogger.LogAsync(ex, $"Failed to load audio file '{audioFilePath}'.").ConfigureAwait(false);
                return null;
            }
        }

        private async Task<AudioObj> PrepareAudioAsync(AudioObj audio, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            AudioObj preparedAudio = new AudioObj(audio.Data.ToArray(), audio.SampleRate, audio.Channels, audio.BitDepth, audio.Name)
            {
                FilePath = audio.FilePath
            };

            if (!await preparedAudio.ResampleAsync(16000, preparedAudio.BitDepth).ConfigureAwait(false))
            {
                preparedAudio.Dispose();
                throw new InvalidOperationException("Failed to resample audio to 16 kHz.");
            }

            if (!await preparedAudio.RechannelAsync(1).ConfigureAwait(false))
            {
                preparedAudio.Dispose();
                throw new InvalidOperationException("Failed to convert audio to mono.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            return preparedAudio;
        }

        private async Task<string> FormatSegmentAsync(SegmentData segment, bool addSpeakers, bool diarizationLogged)
        {
            string text = segment.Text?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(text))
            {
                return string.Empty;
            }

            if (addSpeakers)
            {
                if (!diarizationLogged)
                {
                    await StaticLogger.LogAsync("Speaker diarization is not available with the current Whisper runtime. Prefixing segments with 'Speaker 1'.").ConfigureAwait(false);
                }

                return $"Speaker 1: {text}";
            }

            return text;
        }
    }
}
