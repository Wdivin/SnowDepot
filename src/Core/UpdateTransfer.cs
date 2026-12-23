using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;

namespace SnowDepot;

public readonly record struct DownloadProgress(long Received, long? Total, int Retry = 0)
{
    public int? Percent => Total is > 0 ? (int)Math.Min(100, Received * 100 / Total.Value) : null;
    public string Amount => Percent is { } percent ? $"{percent} %" : FileTree.FormatBytes(Received);

    /// <summary>Например, «43 % из 66,76 МБ».</summary>
    public string Details => Total is > 0 ? $"{Amount} из {FileTree.FormatBytes(Total.Value)}" : Amount;
}

/// <summary>
/// Загрузка с докачкой. Предел считается по тишине: каждая полученная порция его продлевает.
/// Подпись манифеста закрепляет ожидаемый файл, даже если части пришли с разных серверов.
/// </summary>
public sealed class UpdateTransfer(HttpClient http, TimeSpan idle, TimeSpan backoff)
{
    internal const int Retries = 2;

    public static UpdateTransfer CreateDefault() =>
        new(new HttpClient { Timeout = Timeout.InfiniteTimeSpan }, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(2));

    static bool Temporary(HttpRequestException ex) => ex.StatusCode is HttpStatusCode.RequestTimeout or
        HttpStatusCode.TooManyRequests or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway or
        HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout ||
        (ex.StatusCode is null && ex.HttpRequestError is HttpRequestError.Unknown or HttpRequestError.ConnectionError or
            HttpRequestError.NameResolutionError or HttpRequestError.ResponseEnded or HttpRequestError.HttpProtocolError);

    public async Task Download(string url, Stream output, long limit, CancellationToken token,
        IProgress<DownloadProgress>? progress = null, bool resume = false)
    {
        long? total = null;
        EntityTagHeaderValue? tag = null;
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var delay = backoff * (attempt + 1);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            try
            {
                if (!resume)
                {
                    output.SetLength(0);
                    output.Position = 0;
                }
                var offset = output.Position;
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.UserAgent.ParseAdd("SnowDepot");
                if (offset > 0)
                {
                    request.Headers.Range = new RangeHeaderValue(offset, null);
                    if (tag is { IsWeak: false }) request.Headers.IfRange = new RangeConditionHeaderValue(tag);
                }
                deadline.CancelAfter(idle);
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
                if (response.Headers.RetryAfter is { } after)
                {
                    var suggested = after.Delta ?? (after.Date - DateTimeOffset.UtcNow);
                    if (suggested > delay) delay = suggested.Value;
                }
                if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && offset > 0 && attempt < Retries)
                {
                    output.SetLength(0);
                    output.Position = 0;
                    total = null;
                    tag = null;
                    throw new HttpRequestException("Сервер не поддерживает продолжение загрузки.");
                }
                response.EnsureSuccessStatusCode();
                var size = response.Content.Headers.ContentLength;
                if (response.StatusCode == HttpStatusCode.PartialContent)
                {
                    var range = response.Content.Headers.ContentRange;
                    if (offset == 0 || range is null || range.Unit != "bytes" || range.From != offset || range.Length is not > 0 ||
                        range.To != range.Length - 1 || (total is not null && range.Length != total) ||
                        (size is not null && size != range.Length - offset) ||
                        (tag is not null && response.Headers.ETag is not null && !tag.Equals(response.Headers.ETag)))
                        throw new InvalidDataException("Сервер вернул неверный диапазон обновления.");
                    total = range.Length;
                }
                else
                {
                    if (response.StatusCode != HttpStatusCode.OK) throw new InvalidDataException("Неожиданный ответ сервера обновлений.");
                    // Сервер мог не учесть диапазон и прислать файл целиком.
                    output.SetLength(0);
                    output.Position = 0;
                    total = size;
                    tag = response.Headers.ETag;
                }
                if (total > limit) throw new InvalidDataException("Превышен размер файла обновления.");
                deadline.CancelAfter(idle);
                using var input = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
                await Copy(input, output, limit, total, progress, token, deadline).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                if (attempt >= Retries) throw new TimeoutException("Сервер обновлений не передаёт данные. Повтори проверку позже.");
            }
            catch (HttpRequestException ex) when (attempt < Retries && Temporary(ex) && delay <= TimeSpan.FromMinutes(1))
            { /* Повторяются только временные сетевые сбои. */ }
            progress?.Report(new(output.Position, total, attempt + 1));
            await Task.Delay(delay, token).ConfigureAwait(false);
        }
    }

    async Task Copy(Stream input, Stream output, long limit, long? total,
        IProgress<DownloadProgress>? progress, CancellationToken token, CancellationTokenSource deadline)
    {
        var buffer = new byte[81920];
        var timer = Stopwatch.StartNew();
        progress?.Report(new(output.Position, total));
        while (true)
        {
            deadline.CancelAfter(idle);
            int count;
            try { count = await input.ReadAsync(buffer.AsMemory(), deadline.Token).ConfigureAwait(false); }
            catch (IOException ex) { throw new HttpRequestException("Соединение прервано.", ex); }
            deadline.CancelAfter(Timeout.InfiniteTimeSpan);
            if (count == 0) break;
            if (output.Position + count > limit || output.Position + count > total)
                throw new InvalidDataException("Превышен размер файла обновления.");
            await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            if (timer.ElapsedMilliseconds < 150) continue;
            progress?.Report(new(output.Position, total));
            timer.Restart();
        }
        if (total is not null && output.Position != total) throw new HttpRequestException("Файл обновления загружен не полностью.");
        progress?.Report(new(output.Position, total));
    }
}
