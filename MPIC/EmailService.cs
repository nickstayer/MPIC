using MailKit.Net.Smtp;
using MimeKit;
using MegaplanSync.Core.Interfaces;

namespace MPIC
{
    public class EmailService
    {
        private readonly NotificationSettings _settings;
        private readonly ILogger _logger;
        private readonly int _retryCount;
        private readonly TimeSpan _retryDelay;

        public EmailService(NotificationSettings settings, ILogger logger, int retryCount = 2, TimeSpan? retryDelay = null)
        {
            _settings = settings;
            _logger = logger;
            _retryCount = retryCount;
            _retryDelay = retryDelay ?? TimeSpan.FromSeconds(30);
        }

        /// <summary>
        /// Отправляет HTML-уведомление. Повторяет попытку при транзиентных ошибках
        /// (таймаут, обрыв, 5xx), ошибки аутентификации не повторяются.
        /// Возвращает true, только если письмо действительно ушло: от этого зависит,
        /// будет ли отчёт считаться доставленным.
        /// </summary>
        public async Task<bool> SendNotificationAsync(string subject, string body)
        {
            if (_settings == null)
            {
                _logger.LogError("Настройки для отправки уведомлений не заданы. Отправка невозможна.");
                return false;
            }

            try
            {
                await RetryPolicy.ExecuteAsync(
                    ct => SendOnceAsync(subject, body, ct),
                    _retryCount,
                    _retryDelay,
                    _logger,
                    $"отправка письма «{subject}»");

                _logger.LogInformation($"Уведомление успешно отправлено на {_settings.RecipientEmail}");
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogError($"❌Не удалось отправить уведомление «{subject}»: {ex.Message}", logToConsole: true);
                return false;
            }
        }

        private async Task SendOnceAsync(string subject, string body, CancellationToken cancellationToken)
        {
            var message = new MimeMessage();
            message.From.Add(new MailboxAddress("MPIC Notifier", _settings.SenderEmail));
            message.To.Add(new MailboxAddress("", _settings.RecipientEmail));
            message.Subject = subject;

            message.Body = new TextPart("html")
            {
                Text = body
            };

            using var client = new SmtpClient();
            await client.ConnectAsync(_settings.SmtpHost, _settings.SmtpPort, _settings.UseSsl, cancellationToken);
            await client.AuthenticateAsync(_settings.SenderEmail, _settings.SenderPassword, cancellationToken);
            await client.SendAsync(message, cancellationToken);
            await client.DisconnectAsync(true, cancellationToken);
        }
    }
}
