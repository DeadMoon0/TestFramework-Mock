using TestFramework.Core.Steps.Options;
using TestFramework.Mock.Artifacts;
using Xunit;

namespace TestFramework.Mock.Tests;

/// <summary>
/// A mock is found by an identity fixed when its finder is made, so the finder reads no variable.
/// </summary>
public sealed class FinderInputTests
{
    [Fact]
    public void AMockFinderDeclaresNothing()
    {
        StepIOContract contract = new();

        new MockArtifactFinder("billing").DeclareIO(contract);

        Assert.Empty(contract.Inputs);
        Assert.Empty(contract.Outputs);
    }
}
