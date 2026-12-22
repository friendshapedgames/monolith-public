using Godot;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SecretPlanGodot.Core;

/// <summary>
///     A simple key/value store for this machine's preferences, like Unity's <c>PlayerPrefs</c>. It thinly wraps
///     <c>user://EditorPreferences.json</c>. Use it for things like tool and editor state that don't belong in the game's
///     Settings. Reach it through <see cref="LocalClient.Preferences" />.
/// </summary>
/// <remarks>
///     The file is read the first time a preference is used, and written on every Set or Delete. A missing or
///     unreadable file reads as empty, so every getter returns its default. A value stored as a different type than the
///     one asked for also returns the default.
/// </remarks>
public class Preferences
{
    private readonly string _path;
    private JObject? _data;

    /// <param name="path">The json file to read and write, as a user:// or absolute path.</param>
    public Preferences(string path)
    {
        _path = ProjectSettings.GlobalizePath(path);
    }

    private JObject Data => _data ??= Load();

    public bool HasKey(string key)
    {
        return Data.ContainsKey(key);
    }

    public void DeleteKey(string key)
    {
        if (Data.Remove(key))
        {
            Save();
        }
    }

    public bool GetBool(string key, bool defaultValue = false)
    {
        return Get(key, defaultValue);
    }

    public void SetBool(string key, bool value)
    {
        Set(key, value);
    }

    public int GetInt(string key, int defaultValue = 0)
    {
        return Get(key, defaultValue);
    }

    public void SetInt(string key, int value)
    {
        Set(key, value);
    }

    public float GetFloat(string key, float defaultValue = 0f)
    {
        return Get(key, defaultValue);
    }

    public void SetFloat(string key, float value)
    {
        Set(key, value);
    }

    public string GetString(string key, string defaultValue = "")
    {
        return Get(key, defaultValue);
    }

    public void SetString(string key, string value)
    {
        Set(key, value);
    }

    private T Get<T>(string key, T defaultValue)
    {
        if (!Data.TryGetValue(key, out var token))
        {
            return defaultValue;
        }

        try
        {
            var result = token.ToObject<T>();
            return result ?? defaultValue;
        }
        catch (Exception e) when (e is JsonException or FormatException or InvalidCastException or OverflowException
                                      or ArgumentException)
        {
            LocalClient.Error($"Preference {key} in {_path} is {token}, which isn't a {typeof(T).Name}: {e.Message}");
            return defaultValue;
        }
    }

    private void Set<T>(string key, T value) where T : notnull
    {
        Data[key] = JToken.FromObject(value);
        Save();
    }

    private JObject Load()
    {
        return GeneralUtilities.LoadJsonOrDefault<JObject>(_path, _ => { });
    }

    private void Save()
    {
        try
        {
            File.WriteAllText(_path, Data.ToString(Formatting.Indented));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            LocalClient.Error($"Could not save preferences to {_path}: {e.Message}");
        }
    }
}
