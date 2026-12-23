using Xunit;

namespace VardyParty.LocalService.Tests;

/// <summary>
/// For tests that prove a listener was closed by connecting to its port: they run while no other test does, so nothing else in
/// this process can be given the freed port and answer for it (issue 74).
/// </summary>
[CollectionDefinition(nameof(ClosedPortCollection), DisableParallelization = true)]
public sealed class ClosedPortCollection;
