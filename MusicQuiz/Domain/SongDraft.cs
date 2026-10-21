using System.ComponentModel.DataAnnotations;

namespace MusicQuiz.Domain;

public sealed class SongDraft
{
    public string? Id { get; set; }
    [Required(ErrorMessage = "Введите название."), StringLength(200)]
    public string OriginalTitle { get; set; } = "";
    [Required(ErrorMessage = "Введите исполнителя оригинала."), StringLength(200)]
    public string OriginalArtist { get; set; } = "";
    [StringLength(200)] public string? CoverArtist { get; set; }
    [Range(1, 1_000_000, ErrorMessage = "Цена: от 1 до 1000000.")]
    public int Points { get; set; } = 100;
    [Range(1, 10000)] public int Order { get; set; } = 1;
    [StringLength(4000)] public string? Hint { get; set; }
}
