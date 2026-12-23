using RetainerMaid.Core.Execution;

namespace RetainerMaid.Core.Persistence;

public interface IExecutionJournalRepository
{
    void CreateExecutionRun(ExecutionRunRecord run);
    void UpdateRunStatus(string executionId, ExecutionRunStatus status, DateTimeOffset updatedAtUtc);
    void UpsertJournalEntry(ExecutionJournalEntry entry);
    ExecutionRunRecord? LoadExecutionRun(string executionId);
    ExecutionRunRecord? LoadLatestActiveRun(ulong characterContentId);
    void ClearExecutionRuns(ulong characterContentId);
}
