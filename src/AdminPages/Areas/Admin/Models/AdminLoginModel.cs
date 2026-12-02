using System.ComponentModel.DataAnnotations;

namespace SenseNet.AdminPages.Areas.Admin.Models;

public sealed class AdminLoginModel
{
    [Required, StringLength(256)]
    public string? Username { get; set; }
    [Required, StringLength(4096)]
    public string? Password { get; set; }
    public string? ReturnUrl { get; set; }
    public string? Error { get; init; }
}
