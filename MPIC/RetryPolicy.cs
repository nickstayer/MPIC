using MegaplanSync.Core.Interfaces;

namespace MPIC;

/// <summary>
/// Операция не удалась после исчерпания всех попыток.
/// </summary>
public class RetryExhaustedException(string message, Exception? innerException = null)
    : Exception(message, innerException);

/// <summary>
/// Повторяет операцию при транзиентных ошибках: таймаут, обрыв соединения, сокет, 5xx.
/// Ошибки аутентификации не повторяются — за паузу пароль не изменится, а лишние
/// попытки только усугубляют блокировку на стороне почтового провайдера.
/// </summary>
public static class RetryPolicy
{
    public static Task<T> ExecuteAsync<T>(
        Func<CancellationToken, Task<T>> action,
        int attempts,
        TimeSpan delay,
        ILogger logger,
        string operation,
        CancellationToken cancellationToken = default)
    {
        return ExecuteCoreAsync(async ct => await action(ct), attempts, delay, logger, operation, cancellationToken);
    }

    public static Task ExecuteAsync(
        Func<CancellationToken, Task> action,
        int attempts,
        TimeSpan delay,
        ILogger logger,
        string operation,
        CancellationToken cancellationToken = default)
    {
        return ExecuteCoreAsync(async ct =>
        {
            await action(ct);
            return true;
        }, attempts, delay, logger, operation, cancellationToken);
    }

    private static async Task<T> ExecuteCoreAsync<T>(
        Func<CancellationToken, Task<T>> action,
        int attempts,
        TimeSpan delay,
        ILogger logger,
        string operation,
        CancellationToken cancellationToken)
    {
        if (attempts < 1)
            attempts = 1;

        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                return await action(cancellationToken);
            }
            catch (Exception ex) when (!IsTransient(ex))
            {
                logger.LogError($"❌{operation}: невосстановимая ошибка, повторы не выполняются. {ex.GetType().Name}: {ex.Message}", logToConsole: true);
                throw;
            }
            catch (Exception ex) when (attempt >= attempts)
            {
                throw new RetryExhaustedException(
                    $"Операция «{operation}» не удалась после {attempts} попыток: {ex.Message}", ex);
            }
            catch (Exception ex)
            {
                // Остановку службы не превращаем в «транзиентный сбой»
                cancellationToken.ThrowIfCancellationRequested();

                logger.LogWarning(
                    $"⚠️{operation}: попытка {attempt} из {attempts} не удалась " +
                    $"({ex.GetType().Name}: {ex.Message}). Повтор через {delay.TotalSeconds:F0} с.");
                await Task.Delay(delay, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Транзиентная ли ошибка. Всё, что не помечено как невосстановимое,
    /// считаем сетевым/серверным сбоем и повторяем.
    /// </summary>
    public static bool IsTransient(Exception exception) => exception switch
    {
        MailKit.Security.AuthenticationException => false,
        System.Security.Authentication.AuthenticationException => false,
        UnauthorizedAccessException => false,
        _ => true
    };
}
