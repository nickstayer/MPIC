namespace MegaplanSync.Core.Models.Contractor;

/// <summary>
/// JSON-нагрузка запроса карточки контрагента. Нужна только контактная информация:
/// email контрагента — основной признак связи сделки с письмом.
/// </summary>
public static class ContractorPayload
{
    public static string GetContactInfoPayload() =>
        @"{""fields"": [""id"", ""contactInfo""], ""onlyRequestedFields"": true}";
}
