namespace Relay.Core.Configuration;

/// <summary>Reads and atomically writes config.json.</summary>
public sealed class ConfigStore
{
    private readonly string _path;

    public ConfigStore(string path)
    {
        _path = path;
    }

    public string Path => _path;

    public bool Exists => File.Exists(_path);

    /// <summary>Loads the configuration; creates the default configuration when the file does not exist.</summary>
    public RelayConfig LoadOrCreate()
    {
        if (!File.Exists(_path))
        {
            var config = DefaultConfig.Create();
            Save(config);
            return config;
        }

        return Load();
    }

    public RelayConfig Load()
    {
        var json = File.ReadAllText(_path);
        return ConfigSerializer.Deserialize(json);
    }

    /// <summary>Writes to a temporary file first and then replaces the original, so readers never see a partial file.</summary>
    public void Save(RelayConfig config)
    {
        var directory = System.IO.Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = _path + ".tmp";
        using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        using (var writer = new StreamWriter(stream))
        {
            writer.Write(ConfigSerializer.Serialize(config));
            writer.Flush();
            stream.Flush(flushToDisk: true);
        }

        File.Move(tempPath, _path, overwrite: true);
    }
}
