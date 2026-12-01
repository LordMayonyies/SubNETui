using Sub.NETUI.Subsonic;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace Sub.NETUI.UI;

internal sealed class NowPlayingPane : View
{
    private readonly CoverArtView _coverArt;
    private readonly Label _trackLabel;
    private readonly Label _albumLabel;
    private readonly Label _timeLabel;
    private readonly ProgressBar _progressBar;

    public NowPlayingPane()
    {
        Title = "Now Playing";
        BorderStyle = Terminal.Gui.Drawing.LineStyle.Single;

        _coverArt = new CoverArtView
        {
            X = 1,
            Y = 0,
            Width = Dim.Func(_ => _coverArt!.Image is null ? 0 : Math.Min(Viewport.Height * 2, Viewport.Width / 2), null),
            Height = Dim.Fill(),
            Visible = false
        };
        var details = new View
        {
            X = Pos.Right(_coverArt) + 1,
            Y = 0,
            Width = Dim.Fill(1),
            Height = Dim.Fill()
        };
        _trackLabel = new Label { X = 0, Y = 0, Width = Dim.Fill() };
        _albumLabel = new Label { X = 0, Y = 1, Width = Dim.Fill() };
        _progressBar = new ProgressBar { X = 0, Y = 2, Width = Dim.Fill() };
        _timeLabel = new Label { X = 0, Y = 3, Width = Dim.Fill() };
        details.Add(_trackLabel, _albumLabel, _progressBar, _timeLabel);
        Add(_coverArt, details);
        SetMessage("Nothing is playing");
    }

    public void SetMessage(string message)
    {
        _trackLabel.Text = message;
        _albumLabel.Text = string.Empty;
        _timeLabel.Text = string.Empty;
        _progressBar.Fraction = 0;
        SetCoverArt(null);
    }

    public void SetTrack(Song track)
    {
        _trackLabel.Text = string.IsNullOrEmpty(track.Artist) ? track.Title : $"{track.Artist} — {track.Title}";
        _albumLabel.Text = track.Year is > 0 && !string.IsNullOrEmpty(track.Album)
            ? $"{track.Album} ({track.Year})"
            : track.Album ?? string.Empty;
        _timeLabel.Text = "00:00 / 00:00";
        _progressBar.Fraction = 0;
    }

    public void SetCoverArt(CoverArtImage? image)
    {
        _coverArt.Image = image;
        _coverArt.Visible = image is not null;
        SetNeedsLayout();
    }

    public void SetProgress(TimeSpan? position, TimeSpan? duration)
    {
        if (position is null || duration is null || duration.Value.TotalSeconds <= 0)
        {
            return;
        }

        _progressBar.Fraction = (float)Math.Clamp(position.Value.TotalSeconds / duration.Value.TotalSeconds, 0, 1);
        _timeLabel.Text = $"{FormatTime(position.Value)} / {FormatTime(duration.Value)}";
    }

    private static string FormatTime(TimeSpan time)
    {
        return time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss") : time.ToString(@"mm\:ss");
    }
}
