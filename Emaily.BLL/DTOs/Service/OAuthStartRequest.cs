using System;
using System.ComponentModel.DataAnnotations;

namespace Emaily.BLL.DTOs.Service;

public class OAuthStartRequest
{
    [StringLength(150)]
    public string? FromName { get; set; }              // اسم عرض
}
