using System;
using System.Threading.Tasks;
using RudderStack.Model;

namespace RudderStack.Flush
{
    /// <summary>
    /// A component responsibe for flushing an action to the server
    /// </summary>
    public interface IFlushHandler : IDisposable
    {
        /// <summary>
        /// Validates an action and begins the process of flushing it to the server
        /// </summary>
        /// <param name="action">Action.</param>
        Task Process(BaseAction action);

        /// <summary>
        /// Waits for queued delivery for up to 45 seconds. Pending retries continue while the client is open.
        /// </summary>
        void Flush();
    }

    public interface IAsyncFlushHandler : IFlushHandler
    {
        Task FlushAsync();
    }
}
