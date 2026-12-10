namespace ModsDude.Client.Core.Transfers;

/// <summary>
/// Whether anybody is waiting for a download. One nobody is waiting for pays into the background
/// limit as well as the download limit.
/// </summary>
/// <remarks>
/// <b>It can change while the download runs.</b> An apply that needs a file already being downloaded
/// ahead joins that download, and from then on somebody is waiting for it. Read on every slice and
/// every connection, so the change takes effect at once.
/// </remarks>
public sealed class TransferPriority
{
    private volatile bool _background;


    private TransferPriority(bool background, bool canBeBackground)
    {
        _background = background;
        CanBeBackground = canBeBackground;
    }


    /// <summary>Somebody is waiting, and always will be.</summary>
    public static TransferPriority Foreground { get; } = new(background: false, canBeBackground: false);

    public bool IsBackground => _background;

    /// <summary>False only for <see cref="Foreground"/>, which skips the background limit altogether.</summary>
    public bool CanBeBackground { get; }


    /// <summary>A priority that <see cref="Set"/> can move.</summary>
    public static TransferPriority Adjustable(bool background) => new(background, canBeBackground: true);

    public void Set(bool background)
    {
        if (CanBeBackground is false)
        {
            throw new InvalidOperationException("The shared foreground priority cannot change.");
        }

        _background = background;
    }
}
