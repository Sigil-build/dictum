using Dictum.Setup;

namespace Dictum.Integration.Tests;

/// <summary>
/// Every catalog URL, each model file and each plugin archive, answers anonymously with the catalog's size, so a file
/// that moves or turns private fails CI before it fails a user's 'dictum init'. Enabled with DICTUM_CHECK_CATALOG=1
/// (needs the network).
/// </summary>
public class CatalogUrlTests
{
    [Fact]
    public async Task EveryCatalogUrlIsReachableWithTheRightSize()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("DICTUM_CHECK_CATALOG") == "1", "Set DICTUM_CHECK_CATALOG=1 to run");
        using var http = FileDownloader.CreateHttpClient("dictum-ci");
        var files = Catalog.BuiltIn.Entries.SelectMany(e => e.Files.Select(f => (Owner: e.Id, File: f)))
            .Concat(Catalog.BuiltIn.Plugins.SelectMany(p => p.Archives.Select(a => (Owner: $"{p.Id} {a.Key}", File: a.Value))));
        var failures = new List<string>();
        foreach (var (owner, file) in files)
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, file.Url);
            using var response = await http.SendAsync(request, TestContext.Current.CancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                failures.Add($"{owner}: {(int)response.StatusCode} from {file.Url}");
            }
            else if (response.Content.Headers.ContentLength != file.Size)
            {
                failures.Add($"{owner}: {file.File} has size {response.Content.Headers.ContentLength}, catalog says {file.Size}");
            }
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }
}
