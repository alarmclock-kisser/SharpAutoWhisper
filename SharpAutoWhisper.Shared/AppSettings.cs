using System;
using System.Collections.Generic;
using System.Text;

namespace SharpAutoWhisper.Shared
{
    public class AppSettings
    {
        public bool CreateLogFile { get; set; }
        public string LogDirectory { get; set; } = string.Empty;
        public int MaxPreviousLogFiles { get; set; } = -1; // unlimited

        public List<string> ModelDirectories { get; set; } = [];
        public string WhisperModelBinariesUrl { get; set; } = string.Empty;



    }
}
