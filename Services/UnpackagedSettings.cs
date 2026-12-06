using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace scarpa_connection_manager_win.Services;

public class UnpackagedSettings
{
    private static readonly string SettingsDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Scarpa");

    private static readonly string SettingsFile = Path.Combine(SettingsDir, "global_defaults.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public UnpackagedSettingsValues Values { get; } = new();

    public class UnpackagedSettingsValues
    {
        private static readonly object _lock = new();
        private static Dictionary<string, dynamic>? _sharedData;

        private static Dictionary<string, dynamic> EnsureLoaded()
        {
            if (_sharedData != null)
                return _sharedData;

            var loaded = new Dictionary<string, dynamic>(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(SettingsFile))
            {
                try
                {
                    string json = File.ReadAllText(SettingsFile);
                    var temp = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json, JsonOptions);
                    if (temp != null)
                    {
                        foreach (var kvp in temp)
                        {
                            object? parsed = ConvertJsonElement(kvp.Value);
                            if (parsed != null)
                                loaded[kvp.Key] = parsed;
                        }
                    }
                }
                catch { /* Ignore corrupt settings file and start clean */ }
            }

            _sharedData = loaded;
            return _sharedData;
        }

        private static object? ConvertJsonElement(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Number:
                    if (element.TryGetInt32(out int i)) return i;
                    if (element.TryGetInt64(out long l)) return l;
                    if (element.TryGetDouble(out double d)) return d;
                    return null;

                case JsonValueKind.String:
                    return element.GetString() ?? string.Empty;

                case JsonValueKind.True:
                    return true;

                case JsonValueKind.False:
                    return false;

                case JsonValueKind.Array:
                    var list = new List<object?>();
                    foreach (var item in element.EnumerateArray())
                        list.Add(ConvertJsonElement(item));
                    return list;

                case JsonValueKind.Object:
                    var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                    foreach (var prop in element.EnumerateObject())
                        dict[prop.Name] = ConvertJsonElement(prop.Value);
                    return dict;

                default:
                    return null;
            }
        }

        private static void SaveToDisk(Dictionary<string, dynamic> data)
        {
            Directory.CreateDirectory(SettingsDir);
            string json = JsonSerializer.Serialize(data, JsonOptions);
            string tempFile = Path.Combine(SettingsDir, $"global_defaults_{Guid.NewGuid():N}.tmp");

            try
            {
                File.WriteAllText(tempFile, json);
                File.Move(tempFile, SettingsFile, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
                throw;
            }
        }

        public dynamic? this[string key]
        {
            get
            {
                if (string.IsNullOrEmpty(key)) return null;

                lock (_lock)
                {
                    var data = EnsureLoaded();
                    return data.TryGetValue(key, out var val) ? val : null;
                }
            }
            set
            {
                if (string.IsNullOrEmpty(key)) return;

                lock (_lock)
                {
                    var data = EnsureLoaded();

                    if (value is JsonElement je)
                        value = ConvertJsonElement(je);

                    if (value == null)
                        data.Remove(key);
                    else
                        data[key] = value;

                    SaveToDisk(data);
                }
            }
        }
    }
}