using System;
using System.Threading;
using System.Threading.Tasks;
namespace Emaily.BLL.Helpers.Interfaces
{
    public interface IUserLockService
    {
        /// Runs `action` inside a SQL transaction while holding an exclusive lock on the user's row.
        /// Other requests for the same user wait. Requests for other users are not affected.
        Task<T> ExecuteAsync<T>(Guid userId, Func<Task<T>> action, CancellationToken ct = default);
    }
}