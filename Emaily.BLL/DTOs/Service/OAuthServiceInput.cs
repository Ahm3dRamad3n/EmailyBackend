using System;

namespace Emaily.BLL.DTOs.Service;

public class OAuthServiceInput
{
    public string Provider { get; set; } = null!;
    public string FromEmail { get; set; } = null!;     // هوية من المزود
    public string? FromName { get; set; }              // اسم عرض
    public string AccessToken { get; set; } = null!;
    public string RefreshToken { get; set; } = null!;
    public DateTime? TokenExpiry { get; set; }
    public string? ServiceId { get; set; }             // Relink
    public string? NewServiceId { get; set; }          // Add (مولّد من /start)
}
