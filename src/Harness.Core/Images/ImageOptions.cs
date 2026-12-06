namespace TheKrystalShip.Harness.Images;

/// <summary>The harness's picture drawing. Bound from <c>Images</c>.</summary>
public sealed class ImageOptions
{
    public const string Section = "Images";

    /// <summary>Whether the harness draws pictures at all; off leaves the tool out and answers every image route as a host without a daemon.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// The unix socket of the image daemon (tks-vision); the harness is its one client. Blank is a harness with
    /// none: the tools are left out and every image route answers that this host draws no pictures. The
    /// service unit names the daemon's socket.
    /// </summary>
    public string SocketPath { get; set; } = "";

    /// <summary>How long a picture the person never kept or discarded is held.</summary>
    public TimeSpan UndecidedRetention { get; set; } = TimeSpan.FromDays(30);

    /// <summary>How often pictures past their retention are removed.</summary>
    public TimeSpan SweepInterval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>The most jobs one person has drawing or waiting at once; a further one is refused as busy.</summary>
    public int MaxJobsPerPerson { get; set; } = 2;

    /// <summary>How long the presets the daemon listed are remembered before it is asked again.</summary>
    public TimeSpan PresetsCache { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The card broker's name for the image daemon (tks-gpu's tenant): a host whose broker says its job cannot fit beside the
    /// resident models draws no pictures.
    /// </summary>
    public string BrokerTenant { get; set; } = "vision";
}
