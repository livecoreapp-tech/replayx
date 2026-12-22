using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace GamingApp.Services;

public sealed class ApiClient
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    public string BaseUrl { get; set; } = "http://192.168.1.42:8090";
    public string Token { get; set; } = "";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private HttpRequestMessage Request(HttpMethod method, string path)
    {
        var url = path.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? path
            : BaseUrl.TrimEnd('/') + "/" + path.TrimStart('/');
        var req = new HttpRequestMessage(method, url);
        // GitHub API verplicht een User-Agent; onschadelijk voor de eigen server.
        req.Headers.TryAddWithoutValidation("User-Agent", "REPLAYX-Updater/1.0");
        if (!string.IsNullOrEmpty(Token))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        return req;
    }

    public async Task<T> GetJsonAsync<T>(string path)
    {
        using var req = Request(HttpMethod.Get, path);
        using var resp = await Http.SendAsync(req);
        var body = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode)
            throw new Exception($"HTTP {(int)resp.StatusCode}: {Trunc(body)}");
        return JsonSerializer.Deserialize<T>(body, JsonOpts);
    }

    public async Task<T> PostJsonAsync<T>(string path, object payload)
    {
        using var req = Request(HttpMethod.Post, path);
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var resp = await Http.SendAsync(req);
        var body = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode)
            throw new Exception($"HTTP {(int)resp.StatusCode}: {Trunc(body)}");
        if (string.IsNullOrWhiteSpace(body)) return default;
        return JsonSerializer.Deserialize<T>(body, JsonOpts);
    }

    public async Task DownloadAsync(string url, string destination, IProgress<double> progress = null)
    {
        using var req = Request(HttpMethod.Get, url);
        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        resp.EnsureSuccessStatusCode();
        var total = resp.Content.Headers.ContentLength ?? -1;
        Directory.CreateDirectory(Path.GetDirectoryName(destination));
        using (var fs = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var stream = await resp.Content.ReadAsStreamAsync())
        {
            var buffer = new byte[81920];
            long read = 0;
            int n;
            while ((n = await stream.ReadAsync(buffer, 0, buffer.Length)) > 0)
            {
                await fs.WriteAsync(buffer, 0, n);
                read += n;
                if (progress != null && total > 0)
                    progress.Report(read * 100.0 / total);
            }
        }
    }

    private static string Trunc(string s) => s.Length <= 300 ? s : s[..300];
}
