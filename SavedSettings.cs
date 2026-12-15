using System;
using System.IO;
using System.Text.Json;

namespace Aion2Meter
{
    /// <summary>
    /// Things the meter remembers between runs, in %APPDATA%\Aion2Meter\settings.json.
    /// (Settings.cs holds the built-in defaults; this file holds what changed while you used it.)
    ///
    /// To remember something new: add a property here, set it, call Save(). Old files that don't have
    /// the new property just get its default, so nothing breaks.
    /// </summary>
    sealed class SavedSettings
    {
        // ---- what is remembered -----------------------------------------------------------------
        public double? WindowLeft { get; set; }       // null = never saved, use Settings.WindowLeft
        public double? WindowTop { get; set; }
        public bool? Locked { get; set; }

        // ---- load / save ------------------------------------------------------------------------
        static readonly string Folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Aion2Meter");
        public static readonly string FilePath = Path.Combine(Folder, "settings.json");

        static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            WriteIndented = true,                         // easy to read / edit by hand
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        /// <summary>The settings, loaded once at start. Change properties, then call Save().</summary>
        public static SavedSettings Current { get; } = Load();

        static SavedSettings Load()
        {
            try
            {
                if (File.Exists(FilePath))
                    return JsonSerializer.Deserialize<SavedSettings>(File.ReadAllText(FilePath), Json) ?? new SavedSettings();
            }
            catch (Exception) { }                         // broken file: start from defaults (it gets rewritten on next save)
            return new SavedSettings();
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Folder);
                string tmp = FilePath + ".tmp";               // write then swap, so a crash can't leave half a file
                File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
                File.Move(tmp, FilePath, true);
            }
            catch (Exception) { }                         // never let this crash the meter
        }
    }
}
