namespace MPIC;

/// <summary>
/// Данные письма, которые нужны мониторингу интеграции.
/// </summary>
public class EmailDetails
{
    /// <summary>UID письма в папке ящика (используется как точка отсчёта и фолбэк-ключ).</summary>
    public uint Uid { get; set; }

    public string? MessageId { get; set; }
    public string? Sender { get; set; }
    public string? Subject { get; set; }
    public DateTimeOffset ReceivedDate { get; set; }

    /// <summary>Текст тела письма. Нужен для поиска фрагмента в «Сути» сделки.</summary>
    public string? Body { get; set; }
}
