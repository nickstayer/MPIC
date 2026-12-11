namespace MPIC;

/// <summary>
/// Почтовый ящик, monitored app'ом.
/// </summary>
public class MailboxSettings
{
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
}

public class NotificationSettings
{
    public string SmtpHost { get; set; } = string.Empty;
    public int SmtpPort { get; set; }
    public bool UseSsl { get; set; }
    public string SenderEmail { get; set; } = string.Empty;
    public string SenderPassword { get; set; } = string.Empty;

    /// <summary>
    /// Получатели сводного отчёта и уведомлений о сбоях монитора.
    /// Раньше это был один адрес RecipientEmail.
    /// </summary>
    public List<string> ReportEmails { get; set; } = [];

    /// <summary>
    /// Получатели пересылки писем, по которым не создана сделка.
    /// Пустой список — пересылка выключена.
    /// </summary>
    public List<string> ForwardEmails { get; set; } = [];
}

/// <summary>
/// Настройки подключения к IMAP-серверу для чтения писем.
/// </summary>
public class ImapSettings
{
    public string Host { get; set; } = "imap.yandex.ru";
    public int Port { get; set; } = 993;
    public bool UseSsl { get; set; } = true;
    public string MailboxName { get; set; } = "INBOX";
}

/// <summary>
/// Настройки MPIC. Читаются через IConfiguration из секции <see cref="SectionName"/>.
/// Источники: appsettings.json → user secrets → переменные окружения.
/// </summary>
public class RootSettings
{
    public const string SectionName = "MPIC";

    // Настройки API Мегаплана
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string BaseApUrl { get; set; } = string.Empty;

    // Настройки мониторинга
    /// <summary>
    /// Минимальный возраст письма (в минутах), после которого выносится вердикт
    /// «сделка не создана». Ожидания внутри цикла больше нет: сделка засчитывается,
    /// если она создана в любой момент между письмом и моментом проверки.
    /// </summary>
    public int MaxTimeToCreateDealAfterLetter { get; set; }

    /// <summary>
    /// Верхняя граница окна поиска сделки: сделка должна быть создана не позже
    /// чем через столько минут после письма. 0 — без ограничения (сделка
    /// засчитывается, если создана до момента проверки).
    /// </summary>
    public int DealMatchMaxDelayMinutes { get; set; }

    public int RunIntervalMinutes { get; set; }
    public List<MailboxSettings> MonitoredMailboxes { get; set; } = [];

    // Отсев писем, по которым сделки заведомо не создаются (рассылки, роботы, внутренняя почта)
    public List<string> IgnoredSenders { get; set; } = [];
    public List<string> IgnoredDomains { get; set; } = [];

    // Резервное сопоставление: фрагмент тела письма ищем в «Сути» сделки
    public int DealDescriptionSnippetLength { get; set; } = 300;
    public int DealDescriptionSnippetMinLength { get; set; } = 60;

    // Отчёт
    public int ReportMaxRows { get; set; } = 100;
    public int MonitorErrorThrottleHours { get; set; } = 24;
    public int LetterRetentionDays { get; set; } = 30;

    // Повторы при транзиентных ошибках
    public int ImapRetryCount { get; set; } = 3;
    public int ApiRetryCount { get; set; } = 3;
    public int SmtpRetryCount { get; set; } = 2;
    public int RetryDelaySeconds { get; set; } = 30;

    // Настройки почтовых уведомлений
    public NotificationSettings NotificationSettings { get; set; } = new();

    // Настройки IMAP для чтения писем
    public ImapSettings Imap { get; set; } = new();
}
