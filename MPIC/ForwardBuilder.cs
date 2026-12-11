using System.Net;
using System.Text.RegularExpressions;
using MimeKit;
using MimeKit.Utils;

namespace MPIC;

/// <summary>
/// Собирает пересылку исходного письма: тело и все части MIME (включая inline-картинки
/// и вложения) остаются как есть, меняются только адреса, тема, дата и Message-ID.
/// В начало тела добавляется пояснение с настоящим отправителем: <c>From</c> у пересылки —
/// адрес монитора, поэтому без пояснения адрес клиента теряется.
/// </summary>
public static class ForwardBuilder
{
    /// <summary>Заголовок-метка: по нему MPIC не проверяет собственные пересылки (защита от петли).</summary>
    public const string ForwardedHeader = "X-MPIC-Forwarded";

    /// <summary>
    /// Лимит размера пересылаемого письма. Яндекс принимает около 30 МБ на письмо;
    /// 25 МБ оставляют запас на заголовки и перекодирование.
    /// </summary>
    public const long MaxMessageSizeBytes = 25L * 1024 * 1024;

    private static readonly Regex ForwardPrefix = new(@"^\s*(fwd|fw|пересл)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BodyTag = new(@"<body\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Линейка в текстовом пояснении: только ASCII, чтобы не зависеть от клиента.</summary>
    private const string NoticeRule = "--------------------------------------------------";

    /// <summary>
    /// Готовит сообщение к пересылке одному адресату. Исходное сообщение
    /// изменяется на месте: оно только что прочитано из ящика и больше не нужно.
    /// </summary>
    public static MimeMessage Build(
        MimeMessage original,
        string mailbox,
        DateTime receivedUtc,
        string? originalMessageId,
        string recipient,
        string senderEmail)
    {
        var originalFrom = original.From.Mailboxes.ToList();
        var bodyCharset = HeaderTextDecoder.GetBodyCharset(original);

        original.From.Clear();
        original.From.Add(new MailboxAddress("MPIC Notifier", senderEmail));
        original.Sender = null;

        // Отвечать на пересылку логично клиенту, а не монитору.
        // Имя отправителя в таких письмах испорчено тем же чтением Latin-1, что и тема.
        original.ReplyTo.Clear();
        foreach (var address in originalFrom)
        {
            address.Name = HeaderTextDecoder.Repair(address.Name, bodyCharset);
            original.ReplyTo.Add(address);
        }

        original.To.Clear();
        original.Cc.Clear();
        original.Bcc.Clear();
        original.To.Add(MailboxAddress.Parse(recipient));

        original.Subject = BuildSubject(HeaderTextDecoder.Repair(original.Subject, bodyCharset));
        original.Date = DateTimeOffset.Now;
        original.MessageId = MimeUtils.GenerateMessageId();

        // Подпись исходного письма после правок недействительна, а её наличие
        // у копии вызывает ошибки проверки DKIM и подозрения спам-фильтров.
        original.Headers.RemoveAll("DKIM-Signature");

        RemoveHeader(original, ForwardedHeader);
        RemoveHeader(original, "X-MPIC-Mailbox");
        RemoveHeader(original, "X-MPIC-Received");
        RemoveHeader(original, "X-MPIC-Original-Message-Id");

        original.Headers.Add(ForwardedHeader, "1");
        original.Headers.Add("X-MPIC-Mailbox", mailbox);
        original.Headers.Add("X-MPIC-Received", receivedUtc.ToString("u"));

        if (!string.IsNullOrEmpty(originalMessageId))
            original.Headers.Add("X-MPIC-Original-Message-Id", originalMessageId);

        // Адрес клиента есть только в Reply-To, а его показывает не каждый клиент,
        // поэтому дублируем отправителя и причину пересылки в начале тела.
        InsertNotice(
            original,
            FormatSender(originalFrom),
            mailbox,
            receivedUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm"));

        return original;
    }

    /// <summary>
    /// Письмо переслано самим MPIC: такое в мониторинге не участвует.
    /// </summary>
    public static bool IsForwarded(MimeMessage message) =>
        !string.IsNullOrEmpty(message.Headers[ForwardedHeader]);

    private static string BuildSubject(string? subject)
    {
        var text = subject?.Trim() ?? string.Empty;

        if (ForwardPrefix.IsMatch(text))
            return text;

        return text.Length == 0 ? "Fwd:" : $"Fwd: {text}";
    }

    /// <summary>Отправитель в виде «Имя &lt;адрес&gt;»; имя уже починено от моджибейка.</summary>
    private static string FormatSender(List<MailboxAddress> from)
    {
        var formatted = from
            .Select(address => string.IsNullOrWhiteSpace(address.Address)
                ? address.Name?.Trim()
                : string.IsNullOrWhiteSpace(address.Name)
                    ? address.Address
                    : $"{address.Name.Trim()} <{address.Address}>")
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .ToList();

        return formatted.Count == 0 ? "не удалось определить" : string.Join(", ", formatted);
    }

    /// <summary>
    /// Вставляет пояснение в начало тела, сохраняя MIME-структуру: правится первая
    /// текстовая часть каждого вида, поэтому inline-картинки, вложения и
    /// multipart/alternative остаются на месте.
    /// </summary>
    private static void InsertNotice(MimeMessage message, string sender, string mailbox, string received)
    {
        if (message.Body == null)
            return;

        var textParts = new List<TextPart>();
        CollectTextParts(message.Body, textParts);

        var plain = textParts.FirstOrDefault(part => !part.IsHtml);
        var html = textParts.FirstOrDefault(part => part.IsHtml);

        if (plain == null && html == null)
        {
            // Текстовой части нет (например, письмо из одних вложений):
            // пояснение становится отдельной частью перед телом.
            var notice = new TextPart("plain") { Text = BuildNoticeText(sender, mailbox, received) };

            if (message.Body is Multipart multipart)
            {
                multipart.Insert(0, notice);
            }
            else
            {
                var wrapper = new Multipart("mixed");
                wrapper.Add(notice);
                wrapper.Add(message.Body);
                message.Body = wrapper;
            }

            return;
        }

        if (plain != null)
            PrependPlain(plain, BuildNoticeText(sender, mailbox, received));

        if (html != null)
            PrependHtml(html, BuildNoticeHtml(sender, mailbox, received));
    }

    private static void CollectTextParts(MimeEntity entity, List<TextPart> parts)
    {
        switch (entity)
        {
            case TextPart text when !IsAttachment(text):
                parts.Add(text);
                break;

            case Multipart multipart:
                foreach (var child in multipart)
                    CollectTextParts(child, parts);
                break;
        }
    }

    /// <summary>Вложенный .txt не должен получать пояснение наверху.</summary>
    private static bool IsAttachment(MimeEntity entity) =>
        entity.ContentDisposition is { IsAttachment: true } || entity.ContentDisposition?.FileName != null;

    private static void PrependPlain(TextPart part, string notice)
    {
        // Пояснение на русском должно кодироваться всегда: в us-ascii или cp866
        // буквы заменятся вопросительными знаками.
        part.ContentType.Charset = "utf-8";
        part.Text = notice + "\n\n" + part.Text;
    }

    private static void PrependHtml(TextPart part, string notice)
    {
        part.ContentType.Charset = "utf-8";

        var html = part.Text;

        // Вставляем сразу после <body>, чтобы разметка осталась валидной.
        var bodyTag = BodyTag.Match(html);
        part.Text = bodyTag.Success
            ? html[..(bodyTag.Index + bodyTag.Length)] + notice + html[(bodyTag.Index + bodyTag.Length)..]
            : notice + html;
    }

    private static string BuildNoticeText(string sender, string mailbox, string received) => string.Join(
        "\n",
        NoticeRule,
        "Письмо переслано автоматически системой MPIC.",
        "Интеграция почты с Megaplan не создала из этого письма сделку,",
        "поэтому письмо переслано на разбор вручную.",
        $"Отправитель: {sender}",
        $"Ящик: {mailbox}",
        $"Получено: {received}",
        NoticeRule);

    private static string BuildNoticeHtml(string sender, string mailbox, string received) =>
        "<div style=\"margin:0 0 16px 0;padding:10px 12px;border:1px solid #d9d9d9;border-radius:4px;" +
        "background:#f6f6f6;font-family:Arial,Helvetica,sans-serif;font-size:13px;color:#333;\">" +
        "<div style=\"font-weight:bold;margin-bottom:6px;\">Письмо переслано автоматически системой MPIC</div>" +
        "<div style=\"margin-bottom:6px;\">Интеграция почты с Megaplan не создала из этого письма сделку, " +
        "поэтому письмо переслано на разбор вручную.</div>" +
        $"<div><b>Отправитель:</b> {WebUtility.HtmlEncode(sender)}</div>" +
        $"<div><b>Ящик:</b> {WebUtility.HtmlEncode(mailbox)}</div>" +
        $"<div><b>Получено:</b> {WebUtility.HtmlEncode(received)}</div>" +
        "</div>";

    private static void RemoveHeader(MimeMessage message, string name)
    {
        if (message.Headers.Contains(name))
            message.Headers.Remove(name);
    }
}
