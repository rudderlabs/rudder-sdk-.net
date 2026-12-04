using System;
using System.Threading.Tasks;
using RudderStack.Model;

namespace RudderStack.Request
{
    internal enum BatchRequestOutcome
    {
        Succeeded,
        RetryableFailure,
        PermanentFailure
    }

    internal interface IRequestHandler
    {
        Task MakeRequest(Batch batch);
    }

    internal interface IOutcomeRequestHandler : IRequestHandler
    {
        void ReportPendingFailures();
        bool CanRetryBefore(Batch batch, int remainingMillis);
        Task<BatchRequestOutcome> MakeRequestWithOutcome(Batch batch, TimeSpan? deadlineBudget);
    }
}
