using Microsoft.Extensions.Configuration;
using SharpAutoWhisper.Runtime;
using SharpAutoWhisper.Shared;
using System.Text.RegularExpressions;

namespace SharpAutoWhisper.Cli
{
    internal class Program
    {
        static async Task Main(string[] args)
        {
            var appsettings = new ConfigurationBuilder()
                .AddJsonFile("appsettings.json")
                .Build()
                .Get<AppSettings>() ?? new AppSettings();

            string? logDirectory = string.IsNullOrWhiteSpace(appsettings.LogDirectory) ? null : appsettings.LogDirectory;
            StaticLogger.InitializeLogFiles(logDirectory, appsettings.CreateLogFile, appsettings.MaxPreviousLogFiles);
            StaticLogger.SetUiContext(SynchronizationContext.Current ?? new SynchronizationContext());

            using WhisperService whisper = new WhisperService(appsettings);

            Console.WriteLine("SharpAutoWhisper CLI");
            Console.WriteLine("UI language is English by design.");
            Console.WriteLine();

            await PrintHelpAsync().ConfigureAwait(false);
            await PrintLocalModelsAsync(whisper).ConfigureAwait(false);

            if (args.Length > 0)
            {
                bool shouldExitFromArgs = await HandleInputAsync(string.Join(' ', args), whisper).ConfigureAwait(false);
                if (shouldExitFromArgs)
                {
                    return;
                }
            }

            while (true)
            {
                Console.WriteLine();
                Console.Write("Enter a model index or command: ");
                string? input = Console.ReadLine();
                if (string.IsNullOrWhiteSpace(input))
                {
                    continue;
                }

                bool shouldExit = await HandleInputAsync(input, whisper).ConfigureAwait(false);
                if (shouldExit)
                {
                    break;
                }
            }
        }

        private static async Task<bool> HandleInputAsync(string input, WhisperService whisper)
        {
            string trimmedInput = input.Trim();

            if (int.TryParse(trimmedInput, out int index))
            {
                return await LoadByIndexAsync(whisper, index).ConfigureAwait(false);
            }

            List<string> tokens = ParseArguments(trimmedInput);
            if (tokens.Count == 0)
            {
                return false;
            }

            string command = tokens[0];
            switch (command.ToLowerInvariant())
            {
                case "/help":
                    await PrintHelpAsync().ConfigureAwait(false);
                    return false;

                case "/list":
                    await PrintLocalModelsAsync(whisper).ConfigureAwait(false);
                    return false;

                case "/fetch":
                    await FetchModelsAsync(whisper).ConfigureAwait(false);
                    return false;

                case "/download":
                    await DownloadModelAsync(tokens, whisper).ConfigureAwait(false);
                    return false;

                case "/load":
                    await LoadModelAsync(tokens, whisper).ConfigureAwait(false);
                    return false;

                case "/unload":
                    await whisper.UnloadModelAsync().ConfigureAwait(false);
                    return false;

                case "/transcribe":
                    await TranscribeAsync(tokens, whisper).ConfigureAwait(false);
                    return false;

                case "/exit":
                case "/quit":
                    return true;

                default:
                    Console.WriteLine("Unknown command. Use /help to see the available commands.");
                    return false;
            }
        }

        private static async Task<bool> LoadByIndexAsync(WhisperService whisper, int index)
        {
            string[] models = whisper.WhisperModelPaths.ToArray();
            if (index < 0 || index >= models.Length)
            {
                Console.WriteLine("Invalid model index.");
                return false;
            }

            Console.Write("Choose device [cpu/gpu] (default: gpu): ");
            string? deviceInput = Console.ReadLine();
            bool useGpu = !string.Equals(deviceInput?.Trim(), "cpu", StringComparison.OrdinalIgnoreCase);

            string? loadedModel = await whisper.LoadWhisperModelAsync(models[index], useGpu).ConfigureAwait(false);
            if (loadedModel != null)
            {
                Console.WriteLine($"Loaded: {Path.GetFileName(loadedModel)} | Backend: {whisper.LoadedRuntimeLibrary?.ToString() ?? "Unknown"}");
            }

            return false;
        }

        private static async Task LoadModelAsync(IReadOnlyList<string> tokens, WhisperService whisper)
        {
            if (tokens.Count < 2)
            {
                Console.WriteLine("Usage: /load <index|path> [cpu|gpu]");
                return;
            }

            bool useGpu = tokens.Count < 3 || !string.Equals(tokens[2], "cpu", StringComparison.OrdinalIgnoreCase);
            string modelIdentifier = tokens[1];

            if (int.TryParse(modelIdentifier, out int index))
            {
                string[] models = whisper.WhisperModelPaths.ToArray();
                if (index < 0 || index >= models.Length)
                {
                    Console.WriteLine("Invalid model index.");
                    return;
                }

                modelIdentifier = models[index];
            }

            string? loadedModel = await whisper.LoadWhisperModelAsync(modelIdentifier, useGpu).ConfigureAwait(false);
            if (loadedModel != null)
            {
                Console.WriteLine($"Loaded: {Path.GetFileName(loadedModel)} | Backend: {whisper.LoadedRuntimeLibrary?.ToString() ?? "Unknown"}");
            }
        }

        private static async Task FetchModelsAsync(WhisperService whisper)
        {
            Dictionary<string, string> models = await whisper.FetchAvailableModelBinariesAsync().ConfigureAwait(false);
            if (models.Count == 0)
            {
                Console.WriteLine("No remote model binaries were found.");
                return;
            }

            Console.WriteLine("Available remote model binaries:");
            foreach (KeyValuePair<string, string> model in models)
            {
                string sizeText = whisper.AvailableModelSizesInMb.TryGetValue(model.Key, out double? sizeInMb) && sizeInMb.HasValue
                    ? $" (~{sizeInMb.Value:0.0} MB)"
                    : string.Empty;
                Console.WriteLine($"- {model.Key}{sizeText} -> {model.Value}");
            }
        }

        private static async Task DownloadModelAsync(IReadOnlyList<string> tokens, WhisperService whisper)
        {
            if (tokens.Count < 3)
            {
                Console.WriteLine("Usage: /download <url> <model-name>");
                return;
            }

            string url = tokens[1];
            string modelName = tokens[2];
            Progress<double> progress = new Progress<double>(value => Console.Write($"\rDownload progress: {value:P2}"));

            string? downloadedPath = await whisper.DownloadModelBinaryAsync(url, modelName, progress: progress).ConfigureAwait(false);
            Console.WriteLine();

            if (downloadedPath != null)
            {
                Console.WriteLine($"Downloaded model to: {downloadedPath}");
                await PrintLocalModelsAsync(whisper).ConfigureAwait(false);
            }
        }

        private static async Task TranscribeAsync(IReadOnlyList<string> tokens, WhisperService whisper)
        {
            if (tokens.Count < 2)
            {
                Console.WriteLine("Usage: /transcribe <audio-path> [language] [add-speakers:true|false]");
                return;
            }

            string audioPath = tokens[1];
            string language = tokens.Count >= 3 ? tokens[2] : "auto";
            bool addSpeakers = tokens.Count >= 4 && bool.TryParse(tokens[3], out bool parsedAddSpeakers) && parsedAddSpeakers;
            Progress<double> progress = new Progress<double>(value => Console.Write($"\rTranscription progress: {value:P2}"));

            bool producedOutput = false;
            Console.WriteLine("Streaming transcription:");

            await foreach (string segment in whisper.TranscribeAsync(audioPath, language, addSpeakers, progress).ConfigureAwait(false))
            {
                if (string.IsNullOrWhiteSpace(segment))
                {
                    continue;
                }

                producedOutput = true;
                ClearCurrentConsoleLine();
                Console.WriteLine(segment);
            }

            ClearCurrentConsoleLine();
            if (!producedOutput)
            {
                Console.WriteLine("No transcription result was produced.");
            }
        }

        private static void ClearCurrentConsoleLine()
        {
            if (Console.IsOutputRedirected)
            {
                Console.WriteLine();
                return;
            }

            int width = Math.Max(Console.BufferWidth - 1, 0);
            Console.Write('\r');
            if (width > 0)
            {
                Console.Write(new string(' ', width));
                Console.Write('\r');
            }
        }

        private static Task PrintHelpAsync()
        {
            Console.WriteLine("Commands:");
            Console.WriteLine("  [index]                              Load a local model by index and choose cpu/gpu.");
            Console.WriteLine("  /list                                Show local model binaries.");
            Console.WriteLine("  /fetch                               Fetch remote .bin model names and download URLs.");
            Console.WriteLine("  /download <url> <model-name>         Download a model into the first configured models directory.");
            Console.WriteLine("  /load <index|path> [cpu|gpu]         Load a model from the local list or a direct path.");
            Console.WriteLine("  /unload                              Unload the current model.");
            Console.WriteLine("  /transcribe <audio> [language] [add-speakers:true|false]");
            Console.WriteLine("                                       Transcribe an audio file with progress output.");
            Console.WriteLine("  /exit                                Exit the CLI.");
            return Task.CompletedTask;
        }

        private static Task PrintLocalModelsAsync(WhisperService whisper)
        {
            string[] models = whisper.WhisperModelPaths.ToArray();
            Console.WriteLine("Local models:");

            if (models.Length == 0)
            {
                Console.WriteLine("  No local model binaries found.");
                return Task.CompletedTask;
            }

            for (int i = 0; i < models.Length; i++)
            {
                Console.WriteLine($"  [{i}] {Path.GetFileName(models[i])}");
            }

            return Task.CompletedTask;
        }

        private static List<string> ParseArguments(string input)
        {
            return Regex.Matches(input, @"""([^""]*)""|([^\s]+)")
                .Select(match => match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value)
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .ToList();
        }
    }
}
