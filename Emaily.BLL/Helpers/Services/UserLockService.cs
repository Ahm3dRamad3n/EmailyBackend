using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Emaily.BLL.Helpers.Interfaces;
using Emaily.DAL.Entities;
using Microsoft.EntityFrameworkCore;
namespace Emaily.BLL.Helpers.Services
{
    public class UserLockService(EmailyDbContext db) : IUserLockService
    {
        public async Task<T> ExecuteAsync<T>(Guid userId, Func<Task<T>> action, CancellationToken ct = default)
        {
            // Already inside a transaction (nested call): the outer call holds the lock.
            if (db.Database.CurrentTransaction != null)
                return await action();
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            // UPDLOCK + ROWLOCK on this one user row. The next request for the same user blocks here
            // until we commit or roll back. SqlServer default lock wait = command timeout (30s).
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT [Id] FROM [Users] WITH (UPDLOCK, ROWLOCK) WHERE [Id] = {userId}", ct);
            var result = await action();   // count + check + insert, all inside the lock
            await tx.CommitAsync(ct);      // exception => Dispose() rolls back and releases the lock
            return result;
        }
    }
}
// NOTE: UnitOfWork and UserLockService share the same scoped EmailyDbContext, so every
// _uow.CompleteAsync() inside `action` is part of this transaction automatically.
// There is no EnableRetryOnFailure in your UseSqlServer(...) call, so user transactions are allowed.
// If you add a retrying execution strategy later, wrap the whole call in db.Database.CreateExecutionStrategy().ExecuteAsync(...)