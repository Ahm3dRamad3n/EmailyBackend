using Emaily.BLL.DTOs;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Emaily.BLL.Helpers.Interfaces
{
    public interface IOAuthLinkState
    {
        string Protect(OAuthIntent intent, TimeSpan lifetime);
        OAuthIntent? Unprotect(string state);
        void RevokeOAuthLinkState(string state, TimeSpan lifetime);
        bool IsOAuthLinkStateRevoked(string state);
    }
}
