using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Telegram.Bot.Requests;
using Telegram.Bot.Types;

namespace TelegramAggregator.WebAPI.Services.LiveBoard;

// Telegram.Bot 22.10 does not expose the Bot API's rich_message edit parameter.
internal sealed class EditAnimatedBoardRequest(long chatId, int messageId, string html)
    : RequestBase<Message>("editMessageText")
{
    private static readonly string[] AnimationIds = ["live", "goal", "redcard"];

    internal static bool HasAnimation(string html) => AnimationIds.Any(id => References(html, id));

    public override HttpContent ToHttpContent()
    {
        var form = new MultipartFormDataContent();
        try
        {
            var media = new List<object>();
            foreach (var id in AnimationIds.Where(id => References(html, id)))
            {
                var resource = $"TelegramAggregator.WebAPI.Services.LiveBoard.Animations.{id}.gif";
                var stream = typeof(EditAnimatedBoardRequest).Assembly.GetManifestResourceStream(resource)
                    ?? throw new InvalidOperationException($"Missing live board animation asset {id}.");
                var file = new StreamContent(stream);
                file.Headers.ContentType = new MediaTypeHeaderValue("image/gif");
                form.Add(file, id, $"{id}.gif");
                media.Add(new { id, media = new { type = "animation", media = $"attach://{id}" } });
            }

            form.Add(new StringContent(chatId.ToString(System.Globalization.CultureInfo.InvariantCulture)), "chat_id");
            form.Add(new StringContent(messageId.ToString(System.Globalization.CultureInfo.InvariantCulture)), "message_id");
            form.Add(new StringContent(JsonSerializer.Serialize(new { html, is_rtl = true, media }), Encoding.UTF8),
                "rich_message");
            return form;
        }
        catch
        {
            form.Dispose();
            throw;
        }
    }

    private static bool References(string html, string type) =>
        html.Contains($"<video src=\"tg://video?id={type}\">", StringComparison.Ordinal);
}
