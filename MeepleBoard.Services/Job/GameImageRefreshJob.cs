using System.Collections.Concurrent;
using Hangfire;
using MeepleBoard.Domain.Interfaces;
using MeepleBoard.Services.Interfaces;
using Microsoft.Extensions.Logging;

namespace MeepleBoard.Services.Job
{
    /// <summary>
    /// Fetches a game's cover from the BGG when it has none (asked for by the last match on the home screen).
    /// Runs in its own scope through Hangfire, never with the request's services. Looks the game up by id and checks
    /// again that the cover is still missing before calling the BGG; a failure is retried twice and logged.
    /// </summary>
    public class GameImageRefreshJob(IGameRepository games, IBGGService bgg, ILogger<GameImageRefreshJob> logger)
    {
        [AutomaticRetry(Attempts = 2)]
        public async Task ExecuteAsync(Guid gameId)
        {
            var game = await games.GetByIdAsync(gameId, CancellationToken.None);
            if (game == null || !string.IsNullOrWhiteSpace(game.ImageUrl) || game.BGGId == null) return;

            var bggGame = await bgg.GetGameByIdAsync(game.BGGId.Value.ToString(), CancellationToken.None);
            if (string.IsNullOrWhiteSpace(bggGame?.ImageUrl))
            {
                logger.LogInformation("BGG has no cover for game {GameId}.", gameId);
                return;
            }

            game.UpdateBggStats(null, bggGame.ImageUrl, null, null);
            await games.UpdateAsync(game, CancellationToken.None);
            await games.CommitAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// At most one cover request per game every <see cref="Cooldown"/>: opening the home screen again does not ask
    /// the BGG again while the first request is pending or after it found nothing. In memory (one instance).
    /// </summary>
    public class GameImageRefreshRequests
    {
        public static readonly TimeSpan Cooldown = TimeSpan.FromHours(6);
        private readonly ConcurrentDictionary<Guid, DateTime> _requested = new();
        private readonly Func<DateTime> _now;

        public GameImageRefreshRequests() : this(() => DateTime.UtcNow) { }
        public GameImageRefreshRequests(Func<DateTime> now) => _now = now;

        public bool TryClaim(Guid gameId)
        {
            var now = _now();
            var claimed = false;
            _requested.AddOrUpdate(gameId,
                _ => { claimed = true; return now; },
                (_, last) => { if (now - last < Cooldown) return last; claimed = true; return now; });
            if (_requested.Count > 10_000)
                foreach (var (id, last) in _requested)
                    if (now - last >= Cooldown) _requested.TryRemove(id, out _);
            return claimed;
        }
    }
}
