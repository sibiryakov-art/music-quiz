using Microsoft.EntityFrameworkCore;
using MusicQuiz.Domain;

namespace MusicQuiz.Persistence;

public sealed class AppStateEntity
{
    public int Id { get; set; } = 1;
    public string Json { get; set; } = "";
}

public sealed class AdminAccount
{
    public int Id { get; set; } = 1;
    public string UserName { get; set; } = "";
    public string NormalizedUserName { get; set; } = "";
    public string PasswordHash { get; set; } = "";
}

public sealed class QuizDbContext(DbContextOptions<QuizDbContext> options) : DbContext(options)
{
    public DbSet<Song> Songs => Set<Song>();
    public DbSet<AdminAccount> AdminAccounts => Set<AdminAccount>();
    public DbSet<AppStateEntity> AppState => Set<AppStateEntity>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<Song>().HasKey(x => x.Id);
        model.Entity<Song>().HasIndex(x => x.Order);
        model.Entity<AdminAccount>().HasIndex(x => x.NormalizedUserName).IsUnique();
    }
}
