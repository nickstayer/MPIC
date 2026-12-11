using MailKit.Net.Smtp;
using MimeKit;
using MegaplanSync.Core.Interfaces;

namespace MPIC
{
    /// <summary>
    /// Отправка почты MPIC. На один цикл проверки держится одно SMTP-соединение:
    /// сначала уходит сводный отчёт, затем — пересылки писем без сделки.
    /// Соединение открывается лениво; при обрыве следующая попытка подключается заново.
    /// </summary>
    public class EmailService
    {
        private readonly NotificationSettings _settings;
        private readonly ILogger _logger;
        private readonly int _retryCount;
        private readonly TimeSpan _retryDelay;

        private SmtpClient? _client;

        public EmailService(NotificationSettings settings, ILogger logger, int retryCount = 2, TimeSpan? retryDelay = null)
        {
            _settings = settings;
            _logger = logger;
            _retryCount = retryCount;
            _retryDelay = retryDelay ?? TimeSpan.FromSeconds(30);

            ReportEmails = EmailAddresses.Normalize(settings.ReportEmails);
            ForwardEmails = EmailAddresses.Normalize(settings.ForwardEmails);
        }

        /// <summary>Получатели отчёта и уведомлений монитора (нормализованный список).</summary>
        public IReadOnlyList<string> ReportEmails { get; }

        /// <summary>Получатели пересылок (нормализованный список). Пусто — пересылка выключена.</summary>
        public IReadOnlyList<string> ForwardEmails { get; }

        /// <summary>
        /// Отправляет HTML-уведомление на все адреса <see cref="ReportEmails"/>.
        /// Повторы при транзиентных ошибках (таймаут, обрыв, 5xx), ошибки
        /// аутентификации не повторяются. Возвращает true, только если письмо
        /// действительно ушло: от этого зависит, будет ли отчёт считаться доставленным.
        /// </summary>
        public async Task<bool> SendNotificationAsync(
            string subject,
            string body,
            CancellationToken cancellationToken = default)
        {
            if (ReportEmails.Count == 0)
            {
                _logger.LogError("❌Не заданы получатели отчёта (ReportEmails). Отправка невозможна.");
                return false;
            }

            var message = new MimeMessage();
            message.From.Add(new MailboxAddress("MPIC Notifier", _settings.SenderEmail));

            foreach (var email in ReportEmails)
                message.To.Add(MailboxAddress.Parse(email));

            message.Subject = subject;
            message.Body = new TextPart("html")
            {
                Text = body
            };

            var operation = $"отправка письма «{subject}» на {string.Join(", ", ReportEmails)}";
            if (!await SendAsync(message, operation, cancellationToken))
                return false;

            _logger.LogInformation($"Уведомление успешно отправлено на {string.Join(", ", ReportEmails)}");
            return true;
        }

        /// <summary>
        /// Отправляет готовую пересылку одному адресату.
        /// Возвращает true, только если письмо ушло: от этого зависит учёт доставки.
        /// </summary>
        public async Task<bool> SendForwardAsync(
            MimeMessage message,
            string recipient,
            CancellationToken cancellationToken = default)
        {
            var operation = $"пересылка письма «{message.Subject}» на {recipient}";
            return await SendAsync(message, operation, cancellationToken);
        }

        /// <summary>
        /// Закрывает соединение в конце цикла. Ошибки отключения не критичны:
        /// следующая отправка просто подключится заново.
        /// </summary>
        public async Task CloseAsync()
        {
            var client = _client;
            _client = null;

            if (client == null)
                return;

            try
            {
                if (client.IsConnected)
                    await client.DisconnectAsync(true);
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"⚠️Не удалось корректно закрыть SMTP-соединение: {ex.Message}");
            }
            finally
            {
                client.Dispose();
            }
        }

        private async Task<bool> SendAsync(MimeMessage message, string operation, CancellationToken cancellationToken)
        {
            try
            {
                await RetryPolicy.ExecuteAsync(
                    ct => SendOnceAsync(message, ct),
                    _retryCount,
                    _retryDelay,
                    _logger,
                    operation,
                    cancellationToken);

                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Остановка службы — не сбой отправки: попытку не расходуем.
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError($"❌{operation}: {ex.Message}", logToConsole: true);
                return false;
            }
        }

        private async Task SendOnceAsync(MimeMessage message, CancellationToken cancellationToken)
        {
            await EnsureConnectedAsync(cancellationToken);

            try
            {
                await _client!.SendAsync(message, cancellationToken);
            }
            catch
            {
                // Соединение могло разорваться на середине — следующая попытка подключится заново.
                await ResetAsync();
                throw;
            }
        }

        private async Task EnsureConnectedAsync(CancellationToken cancellationToken)
        {
            if (_client is { IsConnected: true })
                return;

            await ResetAsync();

            var client = new SmtpClient();
            try
            {
                await client.ConnectAsync(_settings.SmtpHost, _settings.SmtpPort, _settings.UseSsl, cancellationToken);
                await client.AuthenticateAsync(_settings.SenderEmail, _settings.SenderPassword, cancellationToken);
                _client = client;
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        private async Task ResetAsync()
        {
            var client = _client;
            _client = null;

            if (client == null)
                return;

            try
            {
                if (client.IsConnected)
                    await client.DisconnectAsync(true);
            }
            catch
            {
                // Соединение уже недействительно — важен только Dispose.
            }
            finally
            {
                client.Dispose();
            }
        }
    }
}
