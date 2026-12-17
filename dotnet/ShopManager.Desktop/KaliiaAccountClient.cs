using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;

namespace ShopManager.Desktop;

internal sealed class KaliiaAccountClient
{
    private const string SupabaseUrl = "https://yztithydgdvydaktuxlw.supabase.co";
    private const string PublishableKey = "sb_publishable_UAKFYbxgWOCVRDDdv_0JLg_oIIiubmT";
    private readonly HttpClient _auth = new() { Timeout = TimeSpan.FromSeconds(15) };
    private string? _accessToken;
    private string? _refreshToken;
    private DateTimeOffset _expiresAt;

    public bool IsSignedIn => !string.IsNullOrWhiteSpace(_accessToken);

    public async Task<bool> RestoreAsync(HttpClient server)
    {
        try
        {
            _refreshToken = CredentialStore.Read();
            if (string.IsNullOrWhiteSpace(_refreshToken)) return false;
            await RefreshAsync(server);
            return true;
        }
        catch
        {
            // A temporary network or entitlement-service outage must not erase the saved refresh token.
            _accessToken = null;
            return false;
        }
    }

    public async Task SignInAsync(string email, string password, HttpClient server)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{SupabaseUrl}/auth/v1/token?grant_type=password");
        request.Headers.Add("apikey", PublishableKey);
        request.Content = JsonContent.Create(new { email, password });
        using var response = await _auth.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"ورود به حساب کالیا ناموفق بود (HTTP {(int)response.StatusCode}).");
        using var document = JsonDocument.Parse(body);
        ReadTokens(document.RootElement);
        await PushSessionAsync(server);
    }

    public async Task RefreshAsync(HttpClient server)
    {
        if (string.IsNullOrWhiteSpace(_refreshToken))
            throw new InvalidOperationException("نشست ذخیره‌شده کالیا پیدا نشد.");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{SupabaseUrl}/auth/v1/token?grant_type=refresh_token");
        request.Headers.Add("apikey", PublishableKey);
        request.Content = JsonContent.Create(new { refresh_token = _refreshToken });
        using var response = await _auth.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"تمدید نشست کالیا ناموفق بود (HTTP {(int)response.StatusCode}).");
        using var document = JsonDocument.Parse(body);
        ReadTokens(document.RootElement);
        await PushSessionAsync(server);
    }

    public async Task EnsureFreshAsync(HttpClient server)
    {
        if (string.IsNullOrWhiteSpace(_accessToken))
        {
            _refreshToken ??= CredentialStore.Read();
            if (string.IsNullOrWhiteSpace(_refreshToken))
                throw new InvalidOperationException("برای ثبت یا ویرایش اطلاعات، ابتدا وارد حساب کالیا سافت شوید.");
            await RefreshAsync(server);
            return;
        }
        if (_expiresAt <= DateTimeOffset.UtcNow.AddMinutes(15))
            await RefreshAsync(server);
    }

    public async Task StartTrialAsync(HttpClient server)
    {
        await EnsureFreshAsync(server);
        using var response = await server.PostAsync("local/license/trial", null);
        var body = await response.Content.ReadAsStringAsync();
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(body);
        if (!document.RootElement.TryGetProperty("canWrite", out var allowed) || !allowed.GetBoolean())
            throw new InvalidOperationException("اشتراک آزمایشی فعال نشد یا اجازه ثبت اطلاعات صادر نشد.");
    }

    public async Task<string> StatusTextAsync(HttpClient server)
    {
        using var response = await server.GetAsync("local/license/status");
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode) return "وضعیت اشتراک قابل دریافت نیست.";
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        var status = root.TryGetProperty("status", out var st) ? st.GetString() ?? "نامشخص" : "نامشخص";
        var days = root.TryGetProperty("daysRemaining", out var dr) && dr.TryGetInt32(out var n) ? n : 0;
        var canWrite = root.TryGetProperty("canWrite", out var cw) && cw.GetBoolean();
        var trialAvailable = root.TryGetProperty("trialAvailable", out var trial) && trial.GetBoolean();
        var expires = root.TryGetProperty("expiresAt", out var expiry) && expiry.ValueKind == JsonValueKind.String ? expiry.GetString() : null;
        var expiryText = string.IsNullOrWhiteSpace(expires) ? "" : $" | پایان اعتبار: {expires}";
        return $"وضعیت: {status} | روز باقی‌مانده: {days} | ثبت اطلاعات: {(canWrite ? "مجاز" : "غیرمجاز")} | دوره آزمایشی: {(trialAvailable ? "قابل فعال‌سازی" : "در دسترس نیست")}{expiryText}";
    }

    public async Task LogoutAsync(HttpClient server)
    {
        using var response = await server.PostAsync("local/license/session/clear", null);
        response.EnsureSuccessStatusCode();
        CredentialStore.Delete();
        _accessToken = null;
        _refreshToken = null;
        _expiresAt = DateTimeOffset.MinValue;
    }

    private void ReadTokens(JsonElement root)
    {
        _accessToken = root.GetProperty("access_token").GetString();
        _refreshToken = root.GetProperty("refresh_token").GetString();
        var seconds = root.TryGetProperty("expires_in", out var exp) && exp.TryGetInt32(out var value) ? value : 3600;
        if (string.IsNullOrWhiteSpace(_accessToken) || string.IsNullOrWhiteSpace(_refreshToken))
            throw new InvalidOperationException("پاسخ احراز هویت کالیا ناقص است.");
        _expiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, seconds));
        CredentialStore.Save(_refreshToken);
    }

    private async Task PushSessionAsync(HttpClient server)
    {
        try
        {
            using var response = await server.PostAsJsonAsync("local/license/session", new { access_token = _accessToken });
            var body = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException("نشست حساب دریافت شد، اما سرور ShopManager مجوز اشتراک را تأیید نکرد: " + body);
        }
        catch
        {
            _expiresAt = DateTimeOffset.MinValue;
            throw;
        }
    }
}
