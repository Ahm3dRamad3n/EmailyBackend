using Emaily.DAL.Entities;
using Emaily.DAL.Interfaces;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Emaily.DAL.Repositories
{
    public class SubmissionRepository(EmailyDbContext context) : ISubmissionRepository
    {
        private readonly EmailyDbContext _context = context;

        public async Task<bool> IsOwnerAsync(Guid userId, Guid submissionId)
        {
            return await _context.Submissions
                .AnyAsync(s => s.Id == submissionId && s.Project.UserId == userId);
        }

        public async Task<Dictionary<string, int>> GetSubmissionCountsByTemplateAsync(Guid userId)
        {
            return await _context.Submissions
                .Where(s => s.Template != null && s.Template.Project.UserId == userId)
                .GroupBy(s => s.TemplateId)
                .Select(g => new { TemplateId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.TemplateId, x => x.Count);
        }

        public async Task<bool> TryTransitionAsync(Guid submissionId, string fromStatus, string toStatus)
        {
            var rows = await _context.Submissions
                .Where(s => s.Id == submissionId && s.Status == fromStatus)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, toStatus));

            return rows == 1;
        }

        public async Task<bool> TryFailAsync(Guid submissionId, string fromStatus, string errorMessage)
        {
            var rows = await _context.Submissions
                .Where(s => s.Id == submissionId && s.Status == fromStatus)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, Submission.Statuses.Failed)
                                          .SetProperty(x => x.ErrorMessage, errorMessage));

            return rows == 1;
        }
    }
}
