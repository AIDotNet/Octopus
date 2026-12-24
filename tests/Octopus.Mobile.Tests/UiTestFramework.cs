using System.Reflection;
using AwAUI.Headless;
using AwAUI.UI;
using Octopus.Mobile.Common.Ui;
using Octopus.Mobile.Localization;
using Xunit;
using Xunit.Sdk;
using Xunit.v3;

[assembly: TestFramework(typeof(Octopus.Mobile.Tests.UiTestFramework))]
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Octopus.Mobile.Tests;

/// <summary>
/// Runs every test on one thread that stands for the phone's UI thread, as on a device: what a test awaits comes back
/// to that thread through the app's own <see cref="UiSynchronizationContext"/>, and work posted to the UI runs later,
/// never inside the call that posts it.
/// </summary>
public sealed class UiTestFramework : XunitTestFramework
{
    protected override ITestFrameworkExecutor CreateExecutor(Assembly assembly) => new Executor(new XunitTestAssembly(assembly));

    private sealed class Executor(IXunitTestAssembly assembly) : XunitTestFrameworkExecutor(assembly)
    {
        public override ValueTask RunTestCases(IReadOnlyCollection<IXunitTestCase> testCases, IMessageSink executionMessageSink,
            ITestFrameworkExecutionOptions executionOptions, CancellationToken cancellationToken) =>
            new(UiThread.RunAsync(() => base.RunTestCases(testCases, executionMessageSink, executionOptions, cancellationToken).AsTask()));
    }
}

/// <summary>The one UI thread of the test run and its headless platform.</summary>
internal static class UiThread
{
    private static HeadlessPlatform? s_platform;

    public static HeadlessPlatform Platform => s_platform ?? throw new InvalidOperationException("The test does not run on the UI thread.");

    /// <summary>Runs <paramref name="work"/> on a new UI thread, which serves its queue until the work is done.</summary>
    public static Task RunAsync(Func<Task> work)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                Serve(work);
                completion.SetResult();
            }
            // The test runner awaits the task and reports the failure.
            catch (Exception e)
            {
                completion.SetException(e);
            }
        })
        { IsBackground = true, Name = "UI" };
        if (OperatingSystem.IsWindows()) thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private static void Serve(Func<Task> work)
    {
        var platform = s_platform = new HeadlessPlatform { DefaultScale = 1 };
        Reactive.DefaultDispatcher = platform.Dispatcher;
        UiSynchronizationContext.Install();
        MobileLanguage.Set("zh-CN");
        var running = work();
        while (!running.IsCompleted)
        {
            platform.RunFrame();
            if (!running.IsCompleted) Thread.Sleep(1);
        }
        running.GetAwaiter().GetResult();
    }
}
