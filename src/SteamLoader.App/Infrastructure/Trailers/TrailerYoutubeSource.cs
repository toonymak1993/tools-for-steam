using SteamLoader.App.Infrastructure.Overture;

namespace SteamLoader.App.Infrastructure.Trailers;

/// <summary>
/// TFS Trailers' YouTube access through TFS Overture's yt-dlp. The tools are
/// installed the first time a game page needs them, like Overture does for
/// its automatic theme music; a failed install is not retried on every page.
/// </summary>
public sealed class TrailerYoutubeSource : ITrailerYoutubeSource
{
    private readonly OvertureYoutubeTools _tools;

    public TrailerYoutubeSource(OvertureYoutubeTools tools)
    {
        _tools = tools;
    }

    public async Task<IReadOnlyList<OvertureSearchResult>> SearchAsync(
        string query,
        int count,
        CancellationToken cancellationToken)
    {
        await _tools.EnsureInstalledAsync(cancellationToken).ConfigureAwait(false);
        return await _tools.SearchAsync(query, count, cancellationToken).ConfigureAwait(false);
    }

    public async Task<TrailerStreams?> ResolveStreamsAsync(
        string videoId,
        int maxHeight,
        CancellationToken cancellationToken)
    {
        await _tools.EnsureInstalledAsync(cancellationToken).ConfigureAwait(false);
        var streams = await _tools.ResolveStreamsAsync(videoId, maxHeight, cancellationToken).ConfigureAwait(false);
        return streams is { } value ? new TrailerStreams(value.VideoUrl, value.AudioUrl) : null;
    }
}
