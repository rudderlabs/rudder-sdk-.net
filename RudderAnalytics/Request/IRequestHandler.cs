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
        void QueuePendingFailures();
        bool CanRetryBefore(Batch batch, int remainingMillis);
        Task<BatchRequestOutcome> MakeRequestWithOutcome(Batch batch, TimeSpan? deadlineBudget);

        /// <summary>
        /// Stops retries and retrying reports. A send in progress ends with a final failure after its current attempt.
        /// </summary>
        void Close();

        /// <summary>
        /// Reports one final <c>RetryExhausted</c> failure for a retained batch and forgets the batch.
        /// </summary>
        void FailRetained(Batch batch);
    }
}
