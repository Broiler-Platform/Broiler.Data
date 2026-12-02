namespace Broiler.Data.Core;

internal interface IDerivedTableMembershipStore
{
    bool SupportsDerivedTableMembership { get; }
    IReadOnlyList<string> GetCommittedKeys(string prefix);
}
