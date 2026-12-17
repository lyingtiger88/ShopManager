using System.Net.Http.Json;
using System.Text.Json;

internal sealed record LicenseSnapshot(
    string Status,
    bool CanWrite,
    bool TrialAvailable,
    int DaysRemaining,
    string? ExpiresAt,
    DateTimeOffset? CheckedAt);

internal static class KaliiaLicenseGate
{
    private const string SupabaseUrl = "https://yztithydgdvydaktuxlw.supabase.co";
    private const string PublishableKey = "sb_publishable_UAKFYbxgWOCVRDDdv_0JLg_oIIiubmT";
    private const string ProductId = "shopmanager";
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(12) };
    private static readonly SemaphoreSlim Lock = new(1, 1);
    private static string? _accessToken;
    private static LicenseSnapshot? _snapshot;
    private static DateTimeOffset _lastCheck;

    public static async Task<LicenseSnapshot> SetSessionAsync(string accessToken)
    {
        if (string.IsNullOrWhiteSpace(accessToken) || accessToken.Length > 8192)
            throw new ArgumentException("نشست حساب کالیا معتبر نیست.");
        await Lock.WaitAsync();
        try
        {
            // Never retain a previously authorized account if a replacement session fails validation.
            _accessToken = null;
            _snapshot = null;
            _lastCheck = DateTimeOffset.MinValue;
            var snapshot = await RequestAsync(accessToken, "status");
            _accessToken = accessToken;
            _snapshot = snapshot;
            _lastCheck = DateTimeOffset.UtcNow;
            return snapshot;
        }
        finally { Lock.Release(); }
    }

    public static async Task ClearSessionAsync()
    {
        await Lock.WaitAsync();
        try { _accessToken = null; _snapshot = null; _lastCheck = DateTimeOffset.MinValue; }
        finally { Lock.Release(); }
    }

    public static async Task<LicenseSnapshot> StartTrialAsync()
    {
        await Lock.WaitAsync();
        try
        {
            if (string.IsNullOrWhiteSpace(_accessToken))
                throw new InvalidOperationException("ابتدا وارد حساب کالیا سافت شوید.");
            var snapshot = await RequestAsync(_accessToken, "start_trial");
            _snapshot = snapshot;
            _lastCheck = DateTimeOffset.UtcNow;
            return snapshot;
        }
        finally { Lock.Release(); }
    }

    public static async Task<LicenseSnapshot> StatusAsync()
    {
        await Lock.WaitAsync();
        try
        {
            if (string.IsNullOrWhiteSpace(_accessToken))
                return new LicenseSnapshot("not_signed_in", false, false, 0, null, null);
            if (_snapshot is null || DateTimeOffset.UtcNow - _lastCheck >= TimeSpan.FromMinutes(1))
            {
                _snapshot = await RequestAsync(_accessToken, "status");
                _lastCheck = DateTimeOffset.UtcNow;
            }
            return _snapshot;
        }
        finally { Lock.Release(); }
    }

    public static async Task<bool> CanWriteAsync()
    {
#if DEBUG
        // CI-only switch: unavailable in Release builds and never enabled by the shipped installer.
        if (Environment.GetEnvironmentVariable("SHOPMANAGER_TEST_LICENSE") == "1") return true;
#endif
        try { return (await StatusAsync()).CanWrite; }
        catch { return false; }
    }

    private static async Task<LicenseSnapshot> RequestAsync(string accessToken, string action)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{SupabaseUrl}/functions/v1/kaliia-entitlement");
        request.Headers.Add("apikey", PublishableKey);
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
        request.Content = JsonContent.Create(new { action, product_id = ProductId });
        using var response = await Client.SendAsync(request);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"بررسی اشتراک کالیا ناموفق بود (HTTP {(int)response.StatusCode}).");
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        if (!document.RootElement.TryGetProperty("entitlement", out var value) || value.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("پاسخ سرویس اشتراک معتبر نیست.");
        var product = value.TryGetProperty("product_id", out var p) ? p.GetString() : null;
        if (!string.Equals(product, ProductId, StringComparison.Ordinal))
            throw new InvalidOperationException("مجوز دریافتی متعلق به ShopManager نیست.");
        var status = value.TryGetProperty("status", out var st) ? st.GetString() ?? "unknown" : "unknown";
        var canWrite = value.TryGetProperty("can_write", out var cw) && cw.ValueKind == JsonValueKind.True;
        var trial = value.TryGetProperty("trial_available", out var ta) && ta.ValueKind == JsonValueKind.True;
        var days = value.TryGetProperty("days_remaining", out var dr) && dr.TryGetInt32(out var d) ? Math.Max(0, d) : 0;
        var expires = value.TryGetProperty("expires_at", out var ex) && ex.ValueKind == JsonValueKind.String ? ex.GetString() : null;
        var checkedAt = value.TryGetProperty("checked_at", out var ca) && ca.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(ca.GetString(), out var parsed) ? parsed : DateTimeOffset.UtcNow;
        return new LicenseSnapshot(status, canWrite, trial, days, expires, checkedAt);
    }
}
