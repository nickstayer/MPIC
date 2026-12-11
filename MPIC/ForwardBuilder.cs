using System.Text.RegularExpressions;
using MimeKit;
using MimeKit.Utils;

namespace MPIC;

/// <summary>
/// Собирает пересылку исходного письма: тело и все части MIME (включая inline-картинки
/// и вложения) остаются как есть, меняются только адреса, тема, дата и Message-ID.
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

        original.From.Clear();
        original.From.Add(new MailboxAddress("MPIC Notifier", senderEmail));
        original.Sender = null;

        // Отвечать на пересылку логично клиенту, а не монитору.
        original.ReplyTo.Clear();
        foreach (var address in originalFrom)
            original.ReplyTo.Add(address);

        original.To.Clear();
        original.Cc.Clear();
        original.Bcc.Clear();
        original.To.Add(MailboxAddress.Parse(recipient));

        original.Subject = BuildSubject(original.Subject);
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

    private static void RemoveHeader(MimeMessage message, string name)
    {
        if (message.Headers.Contains(name))
            message.Headers.Remove(name);
    }
}
