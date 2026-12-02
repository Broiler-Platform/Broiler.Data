namespace Broiler.Data.Core;

// Allows cached table state to reject reads if the backing store requires recovery.
internal interface IStoreAvailability
{
    void ThrowIfUnavailable();
}
