using RetainerMaid.Core.Execution;

namespace RetainerMaid.Core.Persistence;

/// <summary>
/// Append-only audit repository for completed or rejected NPC vendor sales.
/// Never updates or deletes historical entries.
/// </summary>
public interface INpcSaleAuditRepository
{
    void AppendSaleAudit(NpcSaleAuditRecord record);
    IReadOnlyList<NpcSaleAuditRecord> GetSaleAuditHistory(ulong characterContentId, int limit = 200);
}
