using System.Collections.Specialized;
using System.ComponentModel;
using System.Net;
using System.Text;
using Xunit;

namespace JeekTools.Tests;

public sealed class CoreTests
{
    [Fact]
    public async Task Hash_ComputesLowercaseSha256()
    {
        var temp = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(temp, "hello");
            const string expected = "2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824";
            Assert.Equal(expected, Hash.GetFileSHA256(temp));
            Assert.Equal(expected, await Hash.GetFileSHA256Async(temp));
        }
        finally
        {
            File.Delete(temp);
        }
    }

    [Fact]
    public async Task StreamExtensions_RejectsZeroBufferSize()
    {
        using var src = new MemoryStream([1, 2, 3]);
        using var dst = new MemoryStream();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => src.CopyToAsync(dst, 0));
    }

    [Fact]
    public async Task HttpClientExtensions_TestUrl_DoesNotMutateTimeout()
    {
        using var client = new HttpClient(new StubHandler(HttpStatusCode.OK))
        {
            Timeout = TimeSpan.FromSeconds(42),
        };
        Assert.True(await client.TestUrl("https://example.test/ping", timeoutMilliseconds: 500));
        Assert.Equal(TimeSpan.FromSeconds(42), client.Timeout);
    }

    [Fact]
    public void FastObservableCollection_RaisesCountAndIndexerOnReplace()
    {
        var list = new FastObservableCollection<int>();
        var props = new List<string?>();
        ((INotifyPropertyChanged)list).PropertyChanged += (_, e) => props.Add(e.PropertyName);

        list.Replace([1, 2, 3]);

        Assert.Contains("Count", props);
        Assert.Contains("Item[]", props);

        list.Synchronize(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Move, 3, 0, 2));
        Assert.Equal([3, 1, 2], list);
    }

    [Fact]
    public async Task TabFile_RoundTripsBomAndNewLine()
    {
        var temp = Path.GetTempFileName();
        try
        {
            var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true).GetBytes("a\tb\r\nc\td\r\n");
            await File.WriteAllBytesAsync(temp, [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("a\tb\r\nc\td\r\n")]);

            var tab = new TabFile();
            Assert.True(await tab.LoadAsync(temp));
            Assert.True(tab.HasUtf8Bom);
            Assert.Equal("\r\n", tab.NewLine);
            Assert.Equal(2, tab.Rows.Count);
            Assert.Equal(["a", "b"], tab.Rows[0]);
            Assert.Equal(["c", "d"], tab.Rows[1]);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    [Fact]
    public async Task ConfigDirectoryWatcher_CoalescesAndIgnoresTmpFiles()
    {
        var dir = Path.Combine(Path.GetTempPath(), "JeekToolsTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var tcs = new TaskCompletionSource<IReadOnlySet<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var watcher = new ConfigDirectoryWatcher(paths => tcs.TrySetResult(paths), TimeSpan.FromMilliseconds(120));
            watcher.Watch(dir);

            await File.WriteAllTextAsync(Path.Combine(dir, "ignored.tmp"), "tmp");
            var realFile = Path.Combine(dir, "settings.json");
            await File.WriteAllTextAsync(realFile, "{}");

            var changed = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains(realFile, changed);
            Assert.DoesNotContain(Path.Combine(dir, "ignored.tmp"), changed);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class StubHandler(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status));
    }
}
