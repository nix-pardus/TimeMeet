using System.Net;
using System.Text;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace TimeMeet.Web;

public sealed record BrowserApiResponse(int StatusCode, string Body);

public static class AntiforgeryApiClient
{
    public static async Task<HttpResponseMessage> PostAsJsonAsync<TRequest>(
        IJSRuntime jsRuntime,
        string requestUri,
        TRequest request)
    {
        var response = await jsRuntime.InvokeAsync<BrowserApiResponse>(
            "timeMeet.postJson",
            requestUri,
            request);

        return new HttpResponseMessage((HttpStatusCode)response.StatusCode)
        {
            Content = new StringContent(response.Body, Encoding.UTF8, "application/json")
        };
    }
}
