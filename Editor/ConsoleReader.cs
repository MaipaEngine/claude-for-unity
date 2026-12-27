using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEditor;

namespace Batta.Claude
{
    /// <summary>
    /// Reads errors and warnings from the Console, compile errors included.
    /// Unity has no public API for this, so it uses the internal one and returns null if that changes.
    /// </summary>
    static class ConsoleReader
    {
        const int MaxErrors = 15, MaxWarnings = 10, MaxLength = 1200, MaxScanned = 5000;

        // Bits of UnityEditor.ConsoleWindow.Mode.
        const int ErrorBits = 1 | 2 | 16 | 64 | 256 | 2048 | 8192 | 131072 | 1048576 | 2097152 | 4194304;
        const int WarningBits = 128 | 512 | 4096;
        // Bits of UnityEditor.ConsoleWindow.ConsoleFlags.
        const int Collapse = 1, ShowWarnings = 256, ShowErrors = 512;

        const BindingFlags Any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        public static string Read()
        {
            try
            {
                return ReadEntries();
            }
            catch (Exception)
            {
                return null;
            }
        }

        static string ReadEntries()
        {
            var editor = typeof(EditorWindow).Assembly;
            var log = editor.GetType("UnityEditor.LogEntries", true);
            var entryType = editor.GetType("UnityEditor.LogEntry", true);
            var flags = log.GetProperty("consoleFlags", Any);
            var getFilter = log.GetMethod("GetFilteringText", Any);
            var setFilter = log.GetMethod("SetFilteringText", Any);
            var getEntry = log.GetMethod("GetEntryInternal", Any);
            var message = entryType.GetField("message", Any);
            var mode = entryType.GetField("mode", Any);

            // The Console's own filters hide entries from this API too, so lift them while reading.
            var oldFlags = (int)flags.GetValue(null);
            var oldFilter = (string)getFilter.Invoke(null, null);
            var newFlags = (oldFlags | ShowWarnings | ShowErrors) & ~Collapse;
            var errors = new List<string>();
            var warnings = new List<string>();
            try
            {
                if (newFlags != oldFlags) flags.SetValue(null, newFlags);
                if (!string.IsNullOrEmpty(oldFilter)) setFilter.Invoke(null, new object[] { "" });

                var count = (int)log.GetMethod("StartGettingEntries", Any).Invoke(null, null);
                try
                {
                    var entry = Activator.CreateInstance(entryType, true);
                    for (var i = Math.Max(0, count - MaxScanned); i < count; i++)
                    {
                        if (!(bool)getEntry.Invoke(null, new[] { i, entry })) continue;
                        var bits = (int)mode.GetValue(entry);
                        if ((bits & ErrorBits) != 0) errors.Add((string)message.GetValue(entry));
                        else if ((bits & WarningBits) != 0) warnings.Add((string)message.GetValue(entry));
                    }
                }
                finally
                {
                    log.GetMethod("EndGettingEntries", Any).Invoke(null, null);
                }
            }
            finally
            {
                if (newFlags != oldFlags) flags.SetValue(null, oldFlags);
                if (!string.IsNullOrEmpty(oldFilter)) setFilter.Invoke(null, new object[] { oldFilter });
            }

            var text = new StringBuilder();
            Append(text, "Error", errors, MaxErrors);
            Append(text, "Warning", warnings, MaxWarnings);
            return text.Length == 0 ? "No errors or warnings." : text.ToString().TrimEnd();
        }

        /// <summary>Newest first, with repeats merged. No repeat counts, so a repeating error does not look new.</summary>
        static void Append(StringBuilder text, string label, List<string> messages, int max)
        {
            messages.Reverse();
            var unique = messages.Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m.Trim()).Distinct().ToList();
            foreach (var item in unique.Take(max))
                text.Append(label).Append(": ")
                    .AppendLine(item.Length > MaxLength ? item.Substring(0, MaxLength) + "..." : item);
            if (unique.Count > max) text.AppendLine($"({unique.Count - max} older {label.ToLowerInvariant()}s left out)");
        }
    }
}
