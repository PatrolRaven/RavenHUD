using System.Windows.Threading;
using Xunit;

namespace RavenHud.Tests;

public class WindowEventMonitorTests
{
    [Fact]
    public void Lifecycle_StartSetTargetAndDispose_SucceedsWithoutErrors()
    {
        Exception? failure = null;
        Thread sta = new(() =>
        {
            Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
            try
            {
                int calls = 0;
                using WindowEventMonitor monitor = new(dispatcher, () => calls++);
                Assert.False(monitor.IsActive);

                monitor.Start();
                Assert.True(monitor.IsActive);

                monitor.SetTargetWindow(0);
                Assert.False(monitor.HasLocationHook);
                Assert.Equal(0, monitor.TargetHandle);

                // Calling Start twice is idempotent and double Dispose is safe.
                monitor.Start();
                Assert.True(monitor.IsActive);

                monitor.Dispose();
                Assert.False(monitor.IsActive);
                monitor.Dispose();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                dispatcher.InvokeShutdown();
            }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        Assert.True(sta.Join(TimeSpan.FromSeconds(5)));
        Assert.Null(failure);
    }
}
