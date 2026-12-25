using System.Windows;
using System.Windows.Threading;

namespace AIGeekTuner.Tests.Views;

[CollectionDefinition("WpfSmoke", DisableParallelization = true)]
public sealed class WpfSmokeCollection : ICollectionFixture<WpfTestHost> { }

// 一个进程只有一份 Application。所有窗口、共享资源与 Dispatcher 在同一个 STA 上创建和销毁。
public sealed class WpfTestHost : IDisposable
{
    private readonly Thread _thread;
    private readonly TaskCompletionSource<Dispatcher> _ready =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public WpfTestHost()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "WPF smoke" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    private void Run()
    {
        try
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/AIGeekTuner;component/Themes/BlueToolboxTheme.xaml")
            });
            _ready.SetResult(app.Dispatcher);
            app.Run();
        }
        catch (Exception error) when (_ready.TrySetException(error)) { }
    }

    public async Task OnUiAsync(Action test, int timeoutSeconds)
    {
        var dispatcher = await _ready.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await dispatcher.InvokeAsync(() =>
        {
            try { test(); }
            finally
            {
                foreach (var window in Application.Current.Windows.Cast<Window>().ToArray())
                    window.Close();
            }
        }).Task.WaitAsync(TimeSpan.FromSeconds(timeoutSeconds));
    }

    public void Dispose()
    {
        if (_ready.Task.IsCompletedSuccessfully)
            _ready.Task.Result.BeginInvoke(() => Application.Current.Shutdown());
        Assert.True(_thread.Join(TimeSpan.FromSeconds(15)), "WPF 测试 Dispatcher 未退出");
    }
}
