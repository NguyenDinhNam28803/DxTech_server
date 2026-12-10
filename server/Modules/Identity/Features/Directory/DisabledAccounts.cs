using Microsoft.EntityFrameworkCore;
using server.Infrastructure.Persistence;
using server.Modules.Identity.Contracts;
using server.Modules.Identity.Domain;

namespace server.Modules.Identity.Features.Directory;

internal sealed class DisabledAccounts(AppDbContext db) : IDisabledAccounts
{
    public async Task<IReadOnlyList<Guid>> FilterDisabledAsync(IReadOnlyCollection<Guid> userIds, CancellationToken ct)
    {
        if (userIds.Count == 0)
        {
            return [];
        }

        Guid[] ids = [.. userIds];
        return await db.Set<User>().AsNoTracking()
            .Where(u => ids.Contains(u.Id) && u.Status == UserStatus.Disabled)
            .Select(u => u.Id)
            .ToListAsync(ct);
    }
}
