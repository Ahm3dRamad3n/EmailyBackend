using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Emaily.BLL.DTOs
{
    public class OAuthIntent
    {
        public Guid UserId { get; set; }
        public string Provider { get; set; } = null!;
        public string ClientOrigin { get; set; } = null!;
        public string? FromName { get; set; }              // اسم عرض
        public string Intent { get; set; } = null!;      // "Add" أو "Relink"
        public string? ServiceId { get; set; }           // Relink
        public string? NewServiceId { get; set; }        // Add (مولّد من السيرفر)
        public string FlowId { get; set; } = null!;      // معرّف التدفق (اسم كوكي الربط بتاعته)
        public string BindingHash { get; set; } = null!; // sha256(bindingId) — ربط بالمتصفح
    }
}
