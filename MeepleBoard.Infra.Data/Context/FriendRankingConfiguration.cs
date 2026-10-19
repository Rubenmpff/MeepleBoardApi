using MeepleBoard.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace MeepleBoard.Infra.Data.Context;
public static class FriendRankingConfiguration
{
    public static void ConfigureFriendRankings(this ModelBuilder model)
    {
        model.Entity<Match>().HasIndex(x => x.GameId);
        model.Entity<Match>().HasIndex(x => new { x.GameId, x.MatchDate });
        model.Entity<FriendRankingPreference>(b => {
            b.HasKey(x => x.UserId); b.Property(x => x.Visibility).HasMaxLength(16).HasDefaultValue("Off");
            b.Property(x => x.PublicConsentVersion).HasMaxLength(24);
            b.HasIndex(x => new { x.Visibility, x.UserId });
            b.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        model.Entity<FriendRankingMatchState>(b => {
            b.HasKey(x => x.MatchId); b.Property(x => x.Version).IsRowVersion();
            b.HasOne<Match>().WithOne().HasForeignKey<FriendRankingMatchState>(x => x.MatchId).OnDelete(DeleteBehavior.Cascade);
        });
        model.Entity<FriendRankingDeclaration>(b => {
            b.HasKey(x => new { x.MatchId, x.UserId }); b.HasIndex(x => x.UserId);
            b.HasOne<Match>().WithMany().HasForeignKey(x => x.MatchId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.NoAction);
        });
        model.Entity<FriendRankingContest>(b => {
            b.HasKey(x => x.Id); b.HasIndex(x => new { x.MatchId, x.Status });
            b.Property(x => x.Reason).HasMaxLength(24); b.Property(x => x.Detail).HasMaxLength(300); b.Property(x => x.Status).HasMaxLength(16);
            b.HasOne<Match>().WithMany().HasForeignKey(x => x.MatchId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne<User>().WithMany().HasForeignKey(x => x.ActorId).OnDelete(DeleteBehavior.NoAction);
        });
    }
}
