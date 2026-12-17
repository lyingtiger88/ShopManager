using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace ShopManager.Server.Licensing;

public sealed record Entitlement(
    string ProductId,
    string Status,
    bool CanWrite,
    bool TrialAvailable,
    int DaysRemaining,
    string? ExpiresAt = null,
    string? CheckedAt = null)
{
    public static Entitlement FromPayload(JsonElement payload) => new(
        payload.TryGetProperty("product_id", out var product) ? product.GetString() ?? "" : "",
        payload.TryGetProperty("status", out var status) ? status.GetString() ?? "unknown" : "unknown",
        payload.TryGetProperty("can_write", out var write) && write.ValueKind == JsonValueKind.True,
        payload.TryGetProperty("trial_available", out var trial) && trial.ValueKind == JsonValueKind.True,
        Math.Max(0, payload.TryGetProperty("days_remaining", out var days) && days.TryGetInt32(out var count) ? count : 0),
        payload.TryGetProperty("expires_at", out var expires) && expires.ValueKind == JsonValueKind.String ? expires.GetString() : null,
        payload.TryGetProperty("checked_at", out var checkedAt) && checkedAt.ValueKind == JsonValueKind.String ? checkedAt.GetString() : null);
}

public sealed class EntitlementException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Server-authoritative Kaliia entitlement client. The caller supplies an already verified
/// account access token. Never place a Supabase service-role key or user password here.
/// </summary>
public sealed class KaliiaLicenseClient
{
    private const string SupabaseUrl = "https://yztithydgdvydaktuxlw.supabase.co";
    private const string PublishableKey = "sb_publishable_UAKFYbxgWOCVRDDdv_0JLg_oIIiubmT";
    private const string ProductId = "shopmanager";
    private readonly Func<CancellationToken, Task<string>> _accessToken;
    private readonly HttpClient _http;

    public KaliiaLicenseClient(Func<CancellationToken, Task<string>> accessToken, HttpClient? httpClient = null)
    {
        _accessToken = accessToken;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
    }

    public Task<Entitlement> RefreshAsync(CancellationToken cancellationToken = default) =>
        RequestAsync("status", cancellationToken);

    public Task<Entitlement> StartTrialAsync(CancellationToken cancellationToken = default) =>
        RequestAsync("start_trial", cancellationToken);

    private async Task<Entitlement> RequestAsync(string action, CancellationToken cancellationToken)
    {
        var token = await _accessToken(cancellationToken);
        if (string.IsNullOrWhiteSpace(token))
            throw new EntitlementException("برای بررسی اشتراک ابتدا وارد حساب تأییدشده شوید.");

        using var request = new HttpRequestMessage(HttpMethod.Post, SupabaseUrl + "/functions/v1/kaliia-entitlement")
        {
            Content = JsonContent.Create(new { action, product_id = ProductId })
        };
        request.Headers.TryAddWithoutValidation("apikey", PublishableKey);
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

        HttpResponseMessage response;
        try { response = await _http.SendAsync(request, cancellationToken); }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        { throw new EntitlementException("ارتباط با سرویس اشتراک برقرار نشد.", ex); }
        catch (HttpRequestException ex)
        { throw new EntitlementException("ارتباط با سرویس اشتراک برقرار نشد.", ex); }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
                throw new EntitlementException($"استعلام اشتراک ناموفق بود (HTTP {(int)response.StatusCode}).");
            if (!response.IsSuccessStatusCode)
                throw new EntitlementException($"استعلام اشتراک ناموفق بود (HTTP {(int)response.StatusCode}).");

            JsonDocument document;
            try { document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken); }
            catch (JsonException ex) { throw new EntitlementException("پاسخ سرویس اشتراک معتبر نیست.", ex); }
            using (document)
            {
                if (!document.RootElement.TryGetProperty("entitlement", out var payload) || payload.ValueKind != JsonValueKind.Object)
                    throw new EntitlementException("پاسخ سرویس اشتراک معتبر نیست.");
                var entitlement = Entitlement.FromPayload(payload);
                if (entitlement.ProductId != ProductId)
                    throw new EntitlementException("شناسه محصول در پاسخ اشتراک مطابقت ندارد.");
                return entitlement;
            }
        }
    }

    public static void RequireWrite(Entitlement? entitlement)
    {
        if (entitlement is null || !entitlement.CanWrite)
            throw new EntitlementException("اشتراک پایان یافته یا تأیید نشده است؛ اطلاعات فقط قابل مشاهده هستند.");
    }
}
