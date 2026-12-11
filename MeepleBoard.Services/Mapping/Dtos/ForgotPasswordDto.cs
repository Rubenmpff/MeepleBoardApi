using System.ComponentModel.DataAnnotations;

namespace MeepleBoard.Services.DTOs
{
    public class ForgotPasswordDto
    {
        [Required(ErrorMessage = "O email é obrigatório.")]
        [EmailAddress(ErrorMessage = "Formato de email inválido.")]
        public string Email { get; set; } = string.Empty;

        public bool IsMobile { get; set; } = false;
    }
}