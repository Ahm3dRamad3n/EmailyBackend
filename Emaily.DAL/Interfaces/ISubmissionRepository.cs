
using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Threading.Tasks;

namespace Emaily.DAL.Interfaces
{
    public interface ISubmissionRepository
    {
        Task<bool> IsOwnerAsync(Guid userId, Guid submissionId);

        Task<Dictionary<string, int>> GetSubmissionCountsByTemplateAsync(Guid userId);

        Task<bool> TryTransitionAsync(Guid submissionId, string fromStatus, string toStatus);

        Task<bool> TryFailAsync(Guid submissionId, string fromStatus, string errorMessage);
    }
}