using System.Text.Json;
using System.Text.Json.Serialization;

namespace Silicon;

public enum TrackKind { Video, Audio }
public enum ClipType { Video, Image, Gif, Audio }

public sealed class MediaClip
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string FilePath { get; set; } = "";
    public ClipType Type { get; set; }

    public double Start { get; set; }
    public double Duration { get; set; }
    public double SourceIn { get; set; }
    public double MediaDuration { get; set; } // 0 = unlimited

    public double Volume { get; set; } = 1.0;

    // Visual placement
    public bool FullFrame { get; set; } = true;
    public double Scale { get; set; } = 0.3;
    public double PosX { get; set; } = 0.97;
    public double PosY { get; set; } = 0.97;

    [JsonIgnore] public double End => Start + Duration;
    [JsonIgnore] public bool IsSourceBound => MediaDuration > 0;
    [JsonIgnore] public string DisplayName => System.IO.Path.GetFileName(FilePath);

    public MediaClip Clone()
    {
        var c = (MediaClip)MemberwiseClone();
        c.Id = Guid.NewGuid();
        return c;
    }
}

public sealed class Track
{
    public string Name { get; set; } = "";
    public TrackKind Kind { get; set; }
    public bool Muted { get; set; }
    public bool IsDefault { get; set; }
    public string Color { get; set; } = "#4C8DFF";
    public List<MediaClip> Clips { get; set; } = new();
}

public sealed class Project
{
    static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public string Name { get; set; } = "Untitled";
    public int Width { get; set; } = 1920;
    public int Height { get; set; } = 1080;
    public int Fps { get; set; } = 30;
    public List<Track> Tracks { get; set; } = new();

    [JsonIgnore]
    public double Duration => Tracks.SelectMany(t => t.Clips).Select(c => c.End).DefaultIfEmpty(0).Max();

    public static Project CreateDefault(string name) => new()
    {
        Name = name,
        Tracks =
        {
            new Track { Name = "Video",        Kind = TrackKind.Video, IsDefault = true, Color = "#4C8DFF" },
            new Track { Name = "Microphone",   Kind = TrackKind.Audio, IsDefault = true, Color = "#2FB67C" },
            new Track { Name = "Screen Audio", Kind = TrackKind.Audio, IsDefault = true, Color = "#E8A33D" },
        }
    };

    public string ToJson() => JsonSerializer.Serialize(this, JsonOpts);
    public static Project FromJson(string json) => JsonSerializer.Deserialize<Project>(json, JsonOpts)!;

    public void Save(string path) => File.WriteAllText(path, ToJson());
    public static Project Load(string path) => FromJson(File.ReadAllText(path));
}
