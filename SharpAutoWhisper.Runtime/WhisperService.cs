using SharpAutoWhisper.Shared;
using System;
using System.Collections.Generic;
using Whisper.net;
using Whisper.net.LibraryLoader;

namespace SharpAutoWhisper.Runtime
{
    public partial class WhisperService : IDisposable
    {
        private readonly AppSettings Settings;
        private readonly SemaphoreSlim stateLock = new(1, 1);
        private WhisperFactory? whisperFactory;
        private readonly Dictionary<string, double?> availableModelSizesInMb = new(StringComparer.OrdinalIgnoreCase);

        public List<string> WhisperModelPaths { get; private set; } = [];
        public RuntimeLibrary? LoadedRuntimeLibrary => RuntimeOptions.LoadedLibrary;
        public IReadOnlyDictionary<string, double?> AvailableModelSizesInMb => this.availableModelSizesInMb;



        public WhisperService(AppSettings appSettings)
        {
            this.Settings = appSettings;

            this.RefreshWhisperModelPaths();
        }



        public string[] GetModels()
        {
            string[] modelDirs = this.Settings.ModelDirectories
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(Directory.Exists)
                .ToArray();

            string[] modelBinPaths = modelDirs.SelectMany(d => Directory.GetFiles(d, "*.bin", SearchOption.AllDirectories)).ToArray();

            return modelBinPaths;
        }

        public string GetPrimaryModelsDirectory()
        {
            string? configuredDirectory = this.Settings.ModelDirectories.FirstOrDefault(d => !string.IsNullOrWhiteSpace(d));

            return Path.GetFullPath(!string.IsNullOrWhiteSpace(configuredDirectory)
                ? configuredDirectory
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "WhisperModels"));
        }

        private void RefreshWhisperModelPaths()
        {
            this.WhisperModelPaths = this.GetModels()
                .OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
                .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }


        public void Dispose()
        {
            this.whisperFactory?.Dispose();
            this.whisperFactory = null;
            this.LoadedModelPath = null;
            this.LoadedOnGpu = null;

            this.stateLock.Dispose();


            GC.SuppressFinalize(this);
        }
    }
}
