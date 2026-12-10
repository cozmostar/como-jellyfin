using System.Net.Http.Json;
using System.Text.Json;
using Como.Jellyfin;

internal static class LiveRequests
{
    public static async Task Run(string path)
    {
        var config = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(path));
        var url = new Uri(config.GetProperty("url").GetString()!);
        var settings = config.GetProperty("settings").Deserialize<RequestSettings>(Store.Json)!;
        if (!url.IsLoopback || !new Uri(settings.Url).IsLoopback) throw new ArgumentException("Nur lokale Testdienste erlaubt.");
        using var cloud = Requests.CreateClient();
        cloud.BaseAddress = new Uri(url.AbsoluteUri.TrimEnd('/') + "/rest/v1/rpc/");
        cloud.DefaultRequestHeaders.Add("apikey", config.GetProperty("publicKey").GetString());
        async Task<JsonElement> Rpc(string name, object body, CancellationToken token)
        {
            using var response = await cloud.PostAsJsonAsync(name, body, Store.Json, token);
            if (!response.IsSuccessStatusCode) throw new HttpRequestException("Lokale Anfrage-RPC fehlgeschlagen", null, response.StatusCode);
            var text = await response.Content.ReadAsStringAsync(token);
            return JsonSerializer.Deserialize<JsonElement>(string.IsNullOrWhiteSpace(text) ? "null" : text);
        }
        using var client = Requests.CreateClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await Requests.Process(settings, config.GetProperty("key").GetString()!, client, Rpc, timeout.Token);
        Console.WriteLine("PASS local native request cycle");
    }
}
