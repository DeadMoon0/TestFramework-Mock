using System;
using System.Linq;
using System.Threading.Tasks;

using Microsoft.Extensions.DependencyInjection;

using TestFramework.Core.Exceptions;
using TestFramework.Core.Timelines;
using TestFramework.Mock.Tests.Fixtures;

using Xunit.Abstractions;

namespace TestFramework.Mock.Tests;

/// <summary>
/// What the environment promises about the composition it is handed: a pack stands in for something the
/// composition registers, the composition is declared once and hosted as declared, and a service that cannot
/// be built says why in the container's own words.
/// </summary>
public class MockCompositionTests(ITestOutputHelper output)
{
    private static readonly Timeline _saveReport = Timeline.Create()
        .Trigger(MockExt.Host((ReportService service) => service.Save("report.txt")))
            .Label("save")
        .Build();

    [Fact]
    public async Task APackForAServiceTheCompositionNeverRegisters_IsRefusedBeforeTheRunStarts()
    {
        // A renamed dependency used to leave the double standing in for nothing, with every count reading zero.
        MockEnvironment environment = MockEnvironment.For(services => services.AddSingleton<ReportService>())
            .Include<FileStorePack>();

        FrameworkConfigurationException refusal = await Assert.ThrowsAsync<FrameworkConfigurationException>(
            () => _saveReport.SetupRun(null, output.WriteLine).SetEnv(environment).RunAsync());

        Assert.Contains(nameof(IFileStore), refusal.Message, StringComparison.Ordinal);
        Assert.Contains(refusal.RecoverySteps, step => step.Contains("IncludeAdditional<FileStorePack>()", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnAdditionalPack_AddsTheServiceTheCompositionLacks()
    {
        MockEnvironment environment = MockEnvironment.For(services => services.AddSingleton<ReportService>())
            .IncludeAdditional<FileStorePack>();

        await _saveReport.SetupRun(null, output.WriteLine).SetEnv(environment).RunAsync(run =>
        {
            Assert.Equal(1, run.Mock<IFileStore>().CountCalls(f => f.CreateFile("report.txt")));
        });
    }

    [Fact]
    public async Task AnAdditionalPackForAServiceTheCompositionRegisters_IsRefused()
    {
        MockEnvironment environment = MockEnvironment.For(services =>
        {
            services.AddSingleton<IFileStore, UnreachableFileStore>();
            services.AddSingleton<ReportService>();
        }).IncludeAdditional<FileStorePack>();

        FrameworkConfigurationException refusal = await Assert.ThrowsAsync<FrameworkConfigurationException>(
            () => _saveReport.SetupRun(null, output.WriteLine).SetEnv(environment).RunAsync());

        Assert.Contains("Include<FileStorePack>()", string.Join(" ", refusal.RecoverySteps), StringComparison.Ordinal);
    }

    [Fact]
    public void TheCompositionIsDeclaredOnce_HoweverOftenItsServicesAreRead()
    {
        int composed = 0;
        MockEnvironment environment = MockEnvironment.For(services =>
        {
            composed++;
            services.AddSingleton<IFileStore, UnreachableFileStore>();
        }).Include<FileStorePack>();

        _ = environment.Nodes;
        _ = environment.Nodes;
        _ = environment.Nodes;

        Assert.Equal(1, composed);
    }

    [Fact]
    public async Task ACompositionThatRegistersDifferentServicesForTheRun_IsRefusedByName()
    {
        // The run was planned against the first composition; hosting a different one would host services the
        // plan never saw.
        int composed = 0;
        MockEnvironment environment = MockEnvironment.For(services =>
        {
            composed++;
            services.AddSingleton<IFileStore, UnreachableFileStore>();
            services.AddSingleton<ReportService>();
            if (composed > 1)
                services.AddSingleton<IAuditLog, NullAuditLog>();
        }).Include<FileStorePack>();

        TimelineRunFailedException failure = await Assert.ThrowsAsync<TimelineRunFailedException>(() => _saveReport.SetupRun(null, output.WriteLine).SetEnv(environment).RunAsync());
        Assert.Contains(failure.FailedSteps, step =>
            step.StepException?.Message.Contains("registered different services", StringComparison.Ordinal) == true
            && step.StepException.Message.Contains(nameof(IAuditLog), StringComparison.Ordinal));
    }

    [Fact]
    public async Task AServiceTheContainerCannotBuild_SaysWhyInTheContainersWords()
    {
        Timeline timeline = Timeline.Create()
            .Trigger(MockExt.Host((NeedsAClock service) => service.Now())).Label("now")
            .Build();
        MockEnvironment environment = MockEnvironment.For(services => services.AddSingleton<NeedsAClock>());

        await timeline.SetupRun(null, output.WriteLine).SetEnv(environment).RunAsync(run =>
        {
            run.ExpectIncomplete();
            FrameworkConfigurationException refusal = Assert.IsType<FrameworkConfigurationException>(run.Step("now").LastResult.Exception);
            Assert.Contains(nameof(NeedsAClock), refusal.Message, StringComparison.Ordinal);
            Assert.Contains(nameof(IClock), refusal.Message, StringComparison.Ordinal);
            Assert.Contains(refusal.RecoverySteps, step => step.Contains("AddLogging()", StringComparison.Ordinal));
        });
    }

    [Fact]
    public async Task AServiceWhoseOwnConstructorFails_FailsTheStepWithItsOwnException()
    {
        // Not the container's failure, and not to be dressed as one: nothing is missing from the composition.
        Timeline timeline = Timeline.Create()
            .Trigger(MockExt.Host((RefusesToStart service) => service.Now())).Label("now")
            .Build();
        MockEnvironment environment = MockEnvironment.For(services => services.AddSingleton<RefusesToStart>());

        await timeline.SetupRun(null, output.WriteLine).SetEnv(environment).RunAsync(run =>
        {
            run.ExpectIncomplete();
            InvalidOperationException failure = Assert.IsType<InvalidOperationException>(run.Step("now").LastResult.Exception);
            Assert.Equal("The system under test refused to start.", failure.Message);
        });
    }

    [Fact]
    public async Task CallsMadeAtTheSameTime_AreEachRecordedOnce_InADistinctOrder()
    {
        // A system under test that fans work out calls its dependencies from several threads at once; every one
        // of those calls is evidence.
        const int calls = 64;
        Timeline timeline = Timeline.Create()
            .Trigger(MockExt.Host((ReportService service) => Parallel.For(0, calls, index => service.Save($"report-{index}.txt"))))
                .Label("fan-out")
            .Build();
        MockEnvironment environment = MockEnvironment.For(services =>
        {
            services.AddSingleton<IFileStore, UnreachableFileStore>();
            services.AddSingleton<ReportService>();
        }).Include<FileStorePack>();

        await timeline.SetupRun(null, output.WriteLine).SetEnv(environment).RunAsync(run =>
        {
            MockInstance<IFileStore> mock = run.Mock<IFileStore>();
            Assert.Equal(calls, mock.RecordedCalls.Count);
            Assert.Equal(calls, mock.RecordedCalls.Select(call => call.Sequence).Distinct().Count());
            Assert.Equal(calls, mock.RecordedCalls.Select(call => call.Arguments[0]).Distinct().Count());
        });
    }

    public interface IClock
    {
        DateTimeOffset Now { get; }
    }

    public sealed class RefusesToStart
    {
        public RefusesToStart() => throw new InvalidOperationException("The system under test refused to start.");

        public DateTimeOffset Now() => DateTimeOffset.UnixEpoch;
    }

    public sealed class NeedsAClock(IClock clock)
    {
        public DateTimeOffset Now() => clock.Now;
    }

    private sealed class NullAuditLog : IAuditLog
    {
        public void Write(string entry)
        {
        }
    }
}
