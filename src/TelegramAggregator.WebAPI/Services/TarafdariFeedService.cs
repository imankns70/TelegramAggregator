using Microsoft.Playwright;

namespace TelegramAggregator.WebAPI.Services;

public sealed class TarafdariFeedService
{
    private readonly IPlaywrightService _playwright;

    public TarafdariFeedService(IPlaywrightService playwright)
    {
        _playwright = playwright;
    }

    public async Task<string> GetFeedAsync(string url, CancellationToken ct)
    {
        await using var context = await _playwright.CreateContextAsync(ct);
        var page = await context.NewPageAsync();
        IResponse initialResponse = null;

        try
        {
            // The first navigation can be an HTML browser-check page. Its script sets a
            // cookie and reloads the same URL; only the later RSS response is usable.
            var feedResponse = await page.RunAndWaitForResponseAsync(
                async () => initialResponse = await page.GotoAsync(url, new PageGotoOptions
                {
                    WaitUntil = WaitUntilState.DOMContentLoaded,
                    Timeout = 30000
                }),
                response => Uri.TryCreate(response.Url, UriKind.Absolute, out var responseUri)
                    && (responseUri.IdnHost.Equals("tarafdari.com", StringComparison.OrdinalIgnoreCase)
                        || responseUri.IdnHost.EndsWith(".tarafdari.com", StringComparison.OrdinalIgnoreCase))
                    && response.Ok
                    && IsXmlResponse(response),
                new PageRunAndWaitForResponseOptions { Timeout = 20000 }).WaitAsync(ct);

            return await feedResponse.TextAsync().WaitAsync(ct);
        }
        catch (Exception exception) when (exception is PlaywrightException or TimeoutException)
        {
            var contentType = initialResponse?.Headers
                .FirstOrDefault(header => header.Key.Equals("content-type", StringComparison.OrdinalIgnoreCase))
                .Value ?? "unknown";
            throw new InvalidDataException(
                $"Tarafdari did not return RSS after the browser check (initial status: {initialResponse?.Status}, content type: {contentType}).",
                exception);
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    private static bool IsXmlResponse(IResponse response) =>
        response.Headers.Any(header =>
            header.Key.Equals("content-type", StringComparison.OrdinalIgnoreCase)
            && (header.Value.Contains("xml", StringComparison.OrdinalIgnoreCase)
                || header.Value.Contains("rss", StringComparison.OrdinalIgnoreCase)));
}
