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
        Task<BatchRequestOutcome> MakeRequestWithOutcome(Batch batch, TimeSpan? deadlineBudget);
    }
}
