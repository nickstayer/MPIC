using MegaplanSync.Core.Interfaces;
using MegaplanSync.Core.Models;
using System.Net.Http.Headers;
using System.Text;

namespace MegaplanSync.ApiClient;

/// <summary>
/// HTTP-клиент API Мегаплана. MPIC использует только чтение сущностей (GET).
/// </summary>
public class MegaApiClient(ILogger logger, string tokenFile,
    string tokenExpAtFile, string baseApiUrl, string username, string password) : IApiClient
{
    public Task<string?> GetEntitiesJsonAsync(string entityName, string? jsonPayload = null) =>
        GetJsonAsync(BuildUrl(entityName, null, jsonPayload));

    public Task<string?> GetEntityJsonAsync(string entityName, string id, string? jsonPayload = null) =>
        GetJsonAsync(BuildUrl(entityName, id, jsonPayload));

    private string BuildUrl(string entityName, string? id, string? jsonPayload)
    {
        var sb = new StringBuilder();
        sb.Append($"{baseApiUrl}/{entityName}");
        if (!string.IsNullOrEmpty(id))
            sb.Append($"/{id}");
        if (jsonPayload != null)
        {
            sb.Append($"?");
            string encodedParams = Uri.EscapeDataString(jsonPayload);
            sb.Append(encodedParams);
        }
        return sb.ToString();
    }

    private async Task<string?> GetJsonAsync(string url)
    {
        var token = new Token(logger, tokenFile, tokenExpAtFile);
        var accessToken = await token.GetAccessTokenAsync(baseApiUrl, username, password);

        using HttpClient client = new();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        HttpResponseMessage response = await client.GetAsync(url);

        if (response.IsSuccessStatusCode)
        {
            logger.LogDebug($"Ответ от api получен");
            return await response.Content.ReadAsStringAsync();
        }
        else
        {
            string errorMessage = await response.Content.ReadAsStringAsync();
            logger.LogDebug($"Ошибка: {response.StatusCode}, {errorMessage}");
            return null;
        }
    }
}
