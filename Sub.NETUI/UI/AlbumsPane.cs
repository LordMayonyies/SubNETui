using Sub.NETUI.Subsonic;

namespace Sub.NETUI.UI;

internal sealed class AlbumsPane() : LibraryListPane<AlbumSummary>("Albums", FormatAlbum)
{
    private static string FormatAlbum(AlbumSummary album)
    {
        string label = album.Year is > 0 ? $"({album.Year}) {album.Name}" : album.Name;
        return album.Duration is > 0
            ? $"{label} - {FormatDuration(TimeSpan.FromSeconds(album.Duration.Value))}"
            : label;
    }

    private static string FormatDuration(TimeSpan duration)
    {
        return duration.TotalHours >= 1 ? duration.ToString(@"h\:mm\:ss") : duration.ToString(@"mm\:ss");
    }
}
