namespace Ledger.Consensus;

/// <summary>
/// Raised when something happens that correct Raft never allows, such as two
/// leaders in one term or a request to cut a committed entry. The replica must halt.
/// </summary>
public sealed class RaftSafetyException(string message) : Exception(message);
