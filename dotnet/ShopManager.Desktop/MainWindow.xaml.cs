using System.Data;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net;
using System.Windows.Media.Imaging;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace ShopManager.Desktop;

public partial class MainWindow : Window
{
    private readonly HttpClient _http = new() { BaseAddress = new Uri("http://127.0.0.1:8765/"), Timeout = TimeSpan.FromSeconds(20) };
    private Process? _serverProcess;
    private bool _ownsServer;
    private JsonDocument? _snapshot;
    private readonly KaliiaAccountClient _account = new();
    private readonly DispatcherTimer _licenseTimer = new() { Interval = TimeSpan.FromMinutes(10) };

    public MainWindow()
    {
        InitializeComponent();
        _licenseTimer.Tick += async (_, _) =>
        {
            try
            {
                var serverReady = await IsServerReady();
                MasterStatus.Text = serverReady ? "سیستم اصلی متصل است" : "ارتباط با سیستم اصلی قطع است";
                MasterStatusDot.Fill = new SolidColorBrush(serverReady ? Colors.ForestGreen : Colors.IndianRed);
                ConnectionStatus.Text = MasterStatus.Text;
                if (!serverReady) throw new InvalidOperationException("ارتباط با سیستم اصلی قطع است.");
                if (_account.IsSignedIn) await _account.EnsureFreshAsync(_http);
                else await _account.RestoreAsync(_http);
                var licenseStatus = await _account.StatusTextAsync(_http);
                FooterStatus.Text = licenseStatus;
                SubscriptionStatus.Text = licenseStatus;
            }
            catch
            {
                FooterStatus.Text = "نشست یا اشتراک کالیا نیازمند بررسی است؛ عملیات نوشتن موقتاً مسدود می‌شود.";
                SubscriptionStatus.Text = "وضعیت اشتراک نیازمند بررسی است";
            }
        };
        Loaded += async (_, _) => await StartAsync();
        Closed += (_, _) => { _licenseTimer.Stop(); if (_ownsServer && _serverProcess is { HasExited: false }) _serverProcess.Kill(true); _http.Dispose(); };
    }

    private async Task StartAsync()
    {
        try
        {
            if (await IsForeignMasterRunning()) throw new InvalidOperationException("یک سرور ShopManager دیگر (احتمالاً نسخه Python) روی پورت 8765 فعال است. پیش از اجرای نسخه .NET آن را متوقف کنید تا دو Master هم‌زمان به پایگاه داده وصل نشوند.");
            if (!await IsServerReady()) StartServerProcess();
            for (var i=0;i<30;i++) { await Task.Delay(700); if (await IsServerReady()) break; }
            if (!await IsServerReady()) throw new InvalidOperationException("سرویس اصلی ShopManager اجرا نشد.");
            ConnectionStatus.Text = "سیستم اصلی متصل است";
            if(!await RequirePasswordAsync()){Close();return;}
            await LoadAndApplyThemeAsync();
            var restored = await _account.RestoreAsync(_http);
            _licenseTimer.Start();
            FooterStatus.Text = restored ? await _account.StatusTextAsync(_http) : "برای ثبت یا ویرایش اطلاعات، از تنظیمات وارد حساب کالیا شوید.";
            await DashboardAsync();
        }
        catch (Exception ex) { ConnectionStatus.Text = "خطای اتصال"; MessageBox.Show(ex.Message,"ShopManager",MessageBoxButton.OK,MessageBoxImage.Error); }
    }

    private async Task<bool> IsServerReady()
    {
        try {
            using var response=await _http.GetAsync("health");if(!response.IsSuccessStatusCode)return false;
            using var doc=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return doc.RootElement.TryGetProperty("implementation",out var impl)&&impl.GetString()=="dotnet";
        } catch { return false; }
    }

    private async Task<bool> IsForeignMasterRunning()
    {
        try {
            using var response=await _http.GetAsync("health");if(!response.IsSuccessStatusCode)return false;
            using var doc=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return doc.RootElement.TryGetProperty("service",out var service)&&service.GetString()=="ShopManager"
                && (!doc.RootElement.TryGetProperty("implementation",out var impl)||impl.GetString()!="dotnet");
        } catch { return false; }
    }

    private void StartServerProcess()
    {
        var serverDirectory=Path.Combine(AppContext.BaseDirectory,"server");
        var serverExe=Path.Combine(serverDirectory,"ShopManager.Server.exe");
        var serverDll=Path.Combine(serverDirectory,"ShopManager.Server.dll");
        if(File.Exists(serverExe))
            _serverProcess=Process.Start(new ProcessStartInfo(serverExe){UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=serverDirectory});
        else if(File.Exists(serverDll))
            _serverProcess=Process.Start(new ProcessStartInfo("dotnet",$"\"{serverDll}\""){UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=serverDirectory});
        else throw new FileNotFoundException("فایل سرویس .NET پیدا نشد.",serverExe);
        _ownsServer=_serverProcess is not null;
    }

    private async Task<bool> RequirePasswordAsync()
    {
        using var response=await _http.GetAsync("local/settings");response.EnsureSuccessStatusCode();
        using var settings=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        if(!settings.RootElement.TryGetProperty("password_hash",out var hash)||string.IsNullOrEmpty(hash.GetString()))return true;
        for(var attempt=1;attempt<=3;attempt++){
            var password=PromptPassword($"رمز برنامه را وارد کنید (تلاش {attempt} از ۳)","ورود به ShopManager");
            if(string.IsNullOrEmpty(password))return false;
            var body=JsonSerializer.Serialize(new{password});
            using var verify=await _http.PostAsync("local/password/verify",new StringContent(body,Encoding.UTF8,"application/json"));
            verify.EnsureSuccessStatusCode();
            using var result=JsonDocument.Parse(await verify.Content.ReadAsStringAsync());
            if(result.RootElement.GetProperty("valid").GetBoolean())return true;
            MessageBox.Show("رمز برنامه صحیح نیست.","ورود ناموفق",MessageBoxButton.OK,MessageBoxImage.Warning);
        }
        return false;
    }

    private async void Settings_Click(object sender,RoutedEventArgs e)
    {
        SetRecordsMode();
        using var response=await _http.GetAsync("local/settings");response.EnsureSuccessStatusCode();
        using var settings=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var currency=settings.RootElement.TryGetProperty("currency",out var value)?value.GetString()??"تومان":"تومان";
        var theme=settings.RootElement.TryGetProperty("theme",out var themeValue)?themeValue.GetString()??"روشن":"روشن";
        PageTitle.Text="تنظیمات";PageSubtitle.Text="تنظیمات محلی برنامه";ActionPanel.Children.Clear();
        var table=new DataTable();table.Columns.Add("تنظیم");table.Columns.Add("مقدار");
        foreach(var property in settings.RootElement.EnumerateObject())if(property.Name!="password_hash")table.Rows.Add(property.Name,property.Value.GetString());
        RecordsGrid.ItemsSource=table.DefaultView;
        AddAction("تغییر رمز برنامه",async()=>await SetPasswordAsync());
        AddAction("تغییر واحد پول",async()=>await SetCurrencyAsync(currency));
        AddAction("ورود به حساب کالیا",async()=>await LoginKaliiaAsync());
        AddAction("ثبت‌نام در وب‌سایت کالیا",()=>{Process.Start(new ProcessStartInfo("https://kaliia.ir"){UseShellExecute=true});return Task.CompletedTask;});
        AddAction("وضعیت حساب و اشتراک",async()=>await ShowKaliiaStatusAsync());
        AddAction("شروع دوره آزمایشی",async()=>await StartKaliiaTrialAsync());
        AddAction("خروج از حساب کالیا",async()=>await LogoutKaliiaAsync());
        var themePicker=new ComboBox{Width=170,Margin=new Thickness(4),Padding=new Thickness(6),ItemsSource=new[]{"سرمه‌ای نئونی","تیره ساده","روشن"},SelectedItem=theme};
        ActionPanel.Children.Add(themePicker);
        AddAction("اعمال تم",async()=>await SetThemeAsync(themePicker.SelectedItem?.ToString()??"روشن"));
    }

    private async Task LoadAndApplyThemeAsync()
    {
        using var response=await _http.GetAsync("local/settings");response.EnsureSuccessStatusCode();
        using var settings=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var theme=settings.RootElement.TryGetProperty("theme",out var value)?value.GetString()??"روشن":"روشن";
        ApplyTheme(theme);
    }

    private async Task SetThemeAsync(string theme)
    {
        if(theme is not ("سرمه‌ای نئونی" or "تیره ساده" or "روشن"))
            throw new InvalidOperationException("تم انتخاب‌شده معتبر نیست.");
        await RunOperationAsync(new{kind="settings_set",@ref=Guid.NewGuid().ToString(),operation_id=Guid.NewGuid().ToString(),key="theme",value=theme});
        ApplyTheme(theme);
        MessageBox.Show("تم برنامه اعمال و ذخیره شد.","ShopManager");
        await SettingsRefreshAsync();
    }

    private void ApplyTheme(string theme)
    {
        var palette=theme switch{
            "تیره ساده"=>(Background:Color.FromRgb(23,27,34),Panel:Color.FromRgb(37,44,54),Text:Color.FromRgb(243,247,255),Sidebar:Color.FromRgb(15,18,24)),
            "روشن"=>(Background:Color.FromRgb(237,242,248),Panel:Colors.White,Text:Color.FromRgb(25,39,58),Sidebar:Color.FromRgb(220,229,240)),
            _=>(Background:Color.FromRgb(6,24,43),Panel:Color.FromRgb(11,34,57),Text:Color.FromRgb(243,247,255),Sidebar:Color.FromRgb(8,16,29))
        };
        var background=new SolidColorBrush(palette.Background);
        var panel=new SolidColorBrush(palette.Panel);
        var foreground=new SolidColorBrush(palette.Text);
        Background=background;
        Foreground=foreground;
        RootLayout.Background=background;
        Sidebar.Background=new SolidColorBrush(palette.Sidebar);
        RecordsGrid.Background=panel;
        RecordsGrid.Foreground=foreground;
        RecordsGrid.RowBackground=panel;
        RecordsGrid.AlternatingRowBackground=background;
        foreach(var text in FindVisualChildren<TextBlock>(this))text.Foreground=foreground;
        foreach(var button in FindVisualChildren<Button>(this)){button.Foreground=foreground;button.Background=panel;}
        PageTitle.Foreground=foreground;
        PageSubtitle.Foreground=foreground;
        ConnectionStatus.Foreground=foreground;
        FooterStatus.Foreground=foreground;
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent) where T:DependencyObject
    {
        if(parent is not Visual && parent is not System.Windows.Media.Media3D.Visual3D)yield break;
        for(var i=0;i<VisualTreeHelper.GetChildrenCount(parent);i++)
        {
            var child=VisualTreeHelper.GetChild(parent,i);
            if(child is T match)yield return match;
            foreach(var nested in FindVisualChildren<T>(child))yield return nested;
        }
    }

    private async Task SettingsRefreshAsync()
    {
        using var response=await _http.GetAsync("local/settings");response.EnsureSuccessStatusCode();
        using var settings=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var currency=settings.RootElement.TryGetProperty("currency",out var value)?value.GetString()??"تومان":"تومان";
        var theme=settings.RootElement.TryGetProperty("theme",out var themeValue)?themeValue.GetString()??"روشن":"روشن";
        PageSubtitle.Text=$"تنظیمات محلی برنامه | تم: {theme} | واحد پول: {currency}";
    }

    private async Task LoginKaliiaAsync()
    {
        var email=PromptText("ایمیل حساب کالیا سافت","ورود به حساب کالیا");
        if(string.IsNullOrWhiteSpace(email))return;
        var password=PromptPassword("رمز حساب کالیا سافت","ورود به حساب کالیا");
        if(string.IsNullOrEmpty(password))return;
        await _account.SignInAsync(email.Trim(),password,_http);
        FooterStatus.Text=await _account.StatusTextAsync(_http);
        MessageBox.Show("ورود به حساب انجام شد. وضعیت اشتراک در نوار پایین نمایش داده می‌شود.","حساب کالیا");
        Settings_Click(this,new RoutedEventArgs());
    }

    private async Task ShowKaliiaStatusAsync()
    {
        var status=await _account.StatusTextAsync(_http);
        FooterStatus.Text=status;
        MessageBox.Show(status,"وضعیت حساب و اشتراک");
    }

    private async Task StartKaliiaTrialAsync()
    {
        await _account.StartTrialAsync(_http);
        FooterStatus.Text=await _account.StatusTextAsync(_http);        MessageBox.Show("دوره آزمایشی فعال شد.","اشتراک کالیا");
    }

    private async Task LogoutKaliiaAsync()
    {
        if(MessageBox.Show("از حساب کالیا خارج شوید؟ ثبت و ویرایش اطلاعات تا ورود مجدد مسدود می‌شود.","خروج از حساب",MessageBoxButton.YesNo,MessageBoxImage.Warning)!=MessageBoxResult.Yes)return;
        await _account.LogoutAsync(_http);
        FooterStatus.Text="از حساب کالیا خارج شده‌اید؛ برنامه در حالت فقط‌خواندنی است.";
        Settings_Click(this,new RoutedEventArgs());
    }

    private async Task SetPasswordAsync()
    {
        if(!await RequirePasswordAsync())return;
        var password=PromptPassword("رمز جدید (حداقل ۶ کاراکتر)","تغییر رمز برنامه");
        if(password.Length<6)throw new InvalidOperationException("رمز برنامه باید حداقل ۶ کاراکتر باشد.");
        var confirm=PromptPassword("تکرار رمز جدید","تغییر رمز برنامه");
        if(password!=confirm)throw new InvalidOperationException("تکرار رمز با رمز جدید یکسان نیست.");
        var body=JsonSerializer.Serialize(new{password});
        using var response=await _http.PostAsync("local/password/set",new StringContent(body,Encoding.UTF8,"application/json"));
        response.EnsureSuccessStatusCode();
        MessageBox.Show("رمز برنامه ذخیره شد.","ShopManager");
        Settings_Click(this,new RoutedEventArgs());
    }

    private async Task SetCurrencyAsync(string current)
    {
        var currency=PromptText("واحد پول (مثلاً تومان یا ریال)","واحد پول",current);
        if(string.IsNullOrWhiteSpace(currency))return;
        if(currency is not ("تومان" or "ریال"))throw new InvalidOperationException("واحد پول فقط می‌تواند تومان یا ریال باشد.");
        await RunOperationAsync(new{kind="settings_set",@ref=Guid.NewGuid().ToString(),operation_id=Guid.NewGuid().ToString(),key="currency",value=currency});
        Settings_Click(this,new RoutedEventArgs());
    }

    private async Task<JsonDocument> SnapshotAsync()
    {
        using var response=await _http.GetAsync("local/snapshot"); response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    private async Task RunOperationAsync(object operation)
    {
        await _account.EnsureFreshAsync(_http);
        var json=JsonSerializer.Serialize(operation);
        using var response=await _http.PostAsync("local/operation",new StringContent(json,Encoding.UTF8,"application/json"));
        var body=await response.Content.ReadAsStringAsync();
        response.EnsureSuccessStatusCode();
        using var result=JsonDocument.Parse(body);
        if(result.RootElement.TryGetProperty("ok",out var ok)&&!ok.GetBoolean())
            throw new InvalidOperationException(result.RootElement.GetProperty("error").GetString());
    }

    private DataTable ToTable(JsonElement array)
    {
        var table=new DataTable();
        if(array.ValueKind!=JsonValueKind.Array||array.GetArrayLength()==0)return table;
        var rows=array.EnumerateArray().ToList();
        foreach(var property in rows[0].EnumerateObject())table.Columns.Add(property.Name);
        foreach(var row in rows){var values=table.NewRow();foreach(var property in row.EnumerateObject())if(table.Columns.Contains(property.Name))values[property.Name]=property.Value.ValueKind switch{
            JsonValueKind.Null=>"",JsonValueKind.String=>property.Value.GetString()!,JsonValueKind.Array=>property.Value.GetRawText(),JsonValueKind.Object=>property.Value.GetRawText(),_=>property.Value.ToString()};table.Rows.Add(values);}
        return table;
    }

    private void ShowTable(string title,string subtitle,string collection)
    {
        SetRecordsMode();
        PageTitle.Text=title;PageSubtitle.Text=subtitle;ActionPanel.Children.Clear();
        var rows=_snapshot!.RootElement.GetProperty(collection);
        RecordsGrid.ItemsSource=ToTable(rows).DefaultView;
        FooterStatus.Text=$"{rows.GetArrayLength()} رکورد";
    }

    private async Task RefreshSnapshotAsync()
    {
        _snapshot?.Dispose();_snapshot=await SnapshotAsync();
    }

    private async Task DashboardAsync()
    {
        await RenderDashboardAsync();
    }

    private async Task LoadAsync(string title,string subtitle,string collection)
    {
        await RefreshSnapshotAsync();ShowTable(title,subtitle,collection);
    }

    private async void Dashboard_Click(object sender,RoutedEventArgs e)=>await DashboardAsync();
    private async void Customers_Click(object sender,RoutedEventArgs e)
    {
        await LoadCustomersWithActionsAsync();
    }
    private async void Inventory_Click(object sender,RoutedEventArgs e)
    {
        await LoadAsync("انبار و کالا","مدیریت موجودی قطعات","items");
        AddAction("ثبت کالای جدید",async()=>await AddItemAsync());
        AddAction("افزایش موجودی",async()=>await RestockAsync());
    }
    private async void Jobs_Click(object sender,RoutedEventArgs e)
    {
        await LoadJobsWithActionsAsync();
    }
    private async void Invoices_Click(object sender,RoutedEventArgs e)
    {
        await LoadAsync("فاکتورها","خلاصه مالی پرونده‌ها","jobs");
        AddAction("نمایش خلاصه فاکتور",async()=>await ShowInvoiceAsync());
    }
    private async void Reports_Click(object sender,RoutedEventArgs e)
    {
        SetRecordsMode();
        await RefreshSnapshotAsync();
        var root=_snapshot!.RootElement;
        PageTitle.Text="گزارش‌ها";PageSubtitle.Text="گزارش‌های کلی فروشگاه و تعمیرگاه";ActionPanel.Children.Clear();
        var summary=new DataTable();summary.Columns.Add("شاخص");summary.Columns.Add("مقدار");
        var customers=root.GetProperty("customers").GetArrayLength();
        var items=root.GetProperty("items").EnumerateArray().ToList();
        var jobs=root.GetProperty("jobs").EnumerateArray().ToList();
        var used=root.GetProperty("job_items").EnumerateArray().ToList();
        var currency="تومان";
        using(var settingsResponse=await _http.GetAsync("local/settings")){
            settingsResponse.EnsureSuccessStatusCode();
            using var settings=JsonDocument.Parse(await settingsResponse.Content.ReadAsStringAsync());
            if(settings.RootElement.TryGetProperty("currency",out var currencyValue))currency=currencyValue.GetString()??"تومان";
        }
        long parts=used.Sum(x=>x.GetProperty("qty").GetInt32()*x.GetProperty("unit_price").GetInt64());
        long labor=jobs.Sum(x=>x.GetProperty("labor").GetInt64());
        long discount=jobs.Sum(x=>x.GetProperty("discount").GetInt64());
        long paid=jobs.Sum(x=>x.GetProperty("paid").GetInt64());
        long inventoryCost=items.Sum(x=>x.GetProperty("qty").GetInt32()*x.GetProperty("cost").GetInt64());
        long inventoryRetail=items.Sum(x=>x.GetProperty("qty").GetInt32()*x.GetProperty("price").GetInt64());
        var active=jobs.Count(x=>x.GetProperty("status").GetString() is not ("تحویل شده" or "تکمیل شده"));
        var lowStock=items.Count(x=>x.GetProperty("qty").GetInt32()<=2);
        var receivable=Math.Max(0,parts+labor-discount-paid);
        summary.Rows.Add("کل پرونده‌ها",jobs.Count);
        summary.Rows.Add("پرونده‌های فعال",active);
        summary.Rows.Add("مشتریان",customers);
        summary.Rows.Add("دریافتی ثبت‌شده",$"{paid:N0} {currency}");
        summary.Rows.Add("اقلام کم‌موجود (۲ عدد یا کمتر)",lowStock);
        summary.Rows.Add("تعداد کالاها",items.Count);
        summary.Rows.Add("تعداد تراکنش‌های انبار",root.GetProperty("stock_log").GetArrayLength());
        summary.Rows.Add("تعداد ردیف‌های قطعات مصرف‌شده",used.Count);
        summary.Rows.Add("ارزش خرید موجودی",$"{inventoryCost:N0} {currency}");
        summary.Rows.Add("ارزش فروش موجودی",$"{inventoryRetail:N0} {currency}");
        summary.Rows.Add("جمع قطعات مصرف‌شده",$"{parts:N0} {currency}");
        summary.Rows.Add("جمع دستمزدها",$"{labor:N0} {currency}");
        summary.Rows.Add("تخفیف‌ها",$"{discount:N0} {currency}");
        summary.Rows.Add("مانده مطالبات",$"{receivable:N0} {currency}");
        RecordsGrid.ItemsSource=summary.DefaultView;
        AddAction("خروجی گزارش PDF/HTML",async()=>await ExportSummaryReportAsync(summary));
    }
    private async Task ExportSummaryReportAsync(DataTable summary)
    {
        var rows=new StringBuilder();
        foreach(DataRow row in summary.Rows)rows.Append($"<tr><th>{H(row[0]?.ToString())}</th><td>{H(row[1]?.ToString())}</td></tr>");
        var html=$"<!doctype html><html lang='fa' dir='rtl'><meta charset='utf-8'><title>گزارش ShopManager</title><style>body{{font:16px Tahoma;direction:rtl;max-width:850px;margin:30px auto;line-height:2}}table{{width:100%;border-collapse:collapse}}td,th{{border:1px solid #aaa;padding:9px;text-align:right}}@media print{{button{{display:none}}}}</style><body><h1>گزارش مدیریتی ShopManager</h1><p>تاریخ تهیه: {DateTime.Now:yyyy-MM-dd HH:mm}</p><table>{rows}</table><button onclick='window.print()'>چاپ / ذخیره PDF</button></body></html>";
        var htmlPath=AppDataPath("Reports",$"summary_{DateTime.Now:yyyyMMdd_HHmmss}.html");
        await File.WriteAllTextAsync(htmlPath,html,Encoding.UTF8);
        await OpenReportAsync(htmlPath,Path.ChangeExtension(htmlPath,".pdf"));
    }
    private async Task ShowInvoiceAsync()
    {
        var row=RecordsGrid.SelectedItem as DataRowView??throw new InvalidOperationException("ابتدا پرونده را انتخاب کنید.");
        await ExportInvoiceAsync(Convert.ToInt64(row["id"]));
    }

    private static string H(string? value)=>WebUtility.HtmlEncode(value??"");
    private string AppDataPath(params string[] parts)
    {
        var path=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),"ShopManager",Path.Combine(parts));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);return path;
    }

    private async Task<JsonElement> FindJobAsync(long id)
    {
        await RefreshSnapshotAsync();
        foreach(var job in _snapshot!.RootElement.GetProperty("jobs").EnumerateArray())
            if(job.GetProperty("id").GetInt64()==id)return job.Clone();
        throw new InvalidOperationException("پرونده پیدا نشد.");
    }

    private async Task<bool> TryCreatePdfAsync(string htmlPath,string pdfPath)
    {
        var candidates=new[]{
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),"Microsoft","Edge","Application","msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"Microsoft","Edge","Application","msedge.exe")
        };
        var edge=candidates.FirstOrDefault(File.Exists);
        if(edge is null)return false;
        var profile=Path.Combine(Path.GetTempPath(),"ShopManagerPdf_"+Guid.NewGuid().ToString("N"));
        Process? process=null;
        try{
            if(File.Exists(pdfPath))File.Delete(pdfPath);
            var start=new ProcessStartInfo(edge){UseShellExecute=false,CreateNoWindow=true};
            start.ArgumentList.Add("--headless");start.ArgumentList.Add("--disable-gpu");start.ArgumentList.Add("--no-pdf-header-footer");
            start.ArgumentList.Add($"--user-data-dir={profile}");start.ArgumentList.Add($"--print-to-pdf={pdfPath}");
            start.ArgumentList.Add(new Uri(htmlPath).AbsoluteUri);
            process=Process.Start(start);if(process is null)return false;
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await process.WaitForExitAsync(timeout.Token);
            return process.ExitCode==0&&File.Exists(pdfPath)&&new FileInfo(pdfPath).Length>0;
        }catch{
            try{if(process is {HasExited:false})process.Kill(true);}catch{}
            return false;
        }finally{
            process?.Dispose();
            try{if(Directory.Exists(profile))Directory.Delete(profile,true);}catch{}
        }
    }

    private async Task OpenReportAsync(string htmlPath,string pdfPath)
    {        if(await TryCreatePdfAsync(htmlPath,pdfPath))
            Process.Start(new ProcessStartInfo(pdfPath){UseShellExecute=true});
        else
            Process.Start(new ProcessStartInfo(htmlPath){UseShellExecute=true});
    }

    private async Task ExportInvoiceAsync(long id)
    {
        var job=await FindJobAsync(id);
        var lines=_snapshot!.RootElement.GetProperty("job_items").EnumerateArray().Where(x=>x.GetProperty("job_id").GetInt64()==id).ToList();
        long parts=0;var rows=new StringBuilder();
        foreach(var line in lines){
            var qty=line.GetProperty("qty").GetInt32();var price=line.GetProperty("unit_price").GetInt64();var amount=qty*price;parts+=amount;
            rows.Append($"<tr><td>{H(line.GetProperty("item_name").GetString())}</td><td>{qty}</td><td>{price:N0}</td><td>{amount:N0}</td></tr>");
        }
        var labor=job.GetProperty("labor").GetInt64();var discount=job.GetProperty("discount").GetInt64();var paid=job.GetProperty("paid").GetInt64();
        var estimateParts=job.GetProperty("estimate_parts").GetInt64();var estimateLabor=job.GetProperty("estimate_labor").GetInt64();
        var total=Math.Max(0,parts+labor-discount);
        var physical=JsonArrayText(job,"physical_condition");var checks=JsonArrayText(job,"intake_checks");
        var reported=job.GetProperty("problem").GetString()??"";var diagnosis=job.GetProperty("diagnosed_fault").GetString()??"";
        var comparison=string.IsNullOrWhiteSpace(diagnosis)?"تشخیص نهایی هنوز ثبت نشده است.":string.IsNullOrWhiteSpace(reported)?"عیب اعلامی مشتری ثبت نشده است.":string.Equals(reported.Trim(),diagnosis.Trim(),StringComparison.OrdinalIgnoreCase)?"عیب تشخیص‌داده‌شده با عیب اعلامی مشتری همخوان است.":"تفاوت بین عیب اعلامی مشتری و تشخیص تعمیرکار وجود دارد.";
        using var settingsResponse=await _http.GetAsync("local/settings");settingsResponse.EnsureSuccessStatusCode();
        using var settingsDoc=JsonDocument.Parse(await settingsResponse.Content.ReadAsStringAsync());
        var currency=settingsDoc.RootElement.TryGetProperty("currency",out var currencyValue)?currencyValue.GetString()??"تومان":"تومان";
        var totalEstimate=estimateParts+estimateLabor;
        var html=$"<!doctype html><html lang='fa' dir='rtl'><meta charset='utf-8'><title>فاکتور {H(job.GetProperty("order_code").GetString())}</title><style>body{{font:16px Tahoma;direction:rtl;max-width:900px;margin:30px auto;line-height:2;color:#202634}}table{{width:100%;border-collapse:collapse}}td,th{{border:1px solid #aaa;padding:8px;text-align:right}}th{{background:#eef3fa}}.sum{{margin-top:20px;padding:18px;background:#eef3fa}}@media print{{button{{display:none}}}}</style><body><h1>فاکتور تعمیر / فروش ShopManager</h1><p>شماره: {H(job.GetProperty("order_code").GetString())} | تاریخ: {H(job.GetProperty("created_at").GetString())}</p><p>مشتری: {H(job.GetProperty("customer_name").GetString())} | تماس: {H(job.GetProperty("phone").GetString())}</p><p>آدرس: {H(job.GetProperty("address").GetString())}</p><p>دستگاه: {H(job.GetProperty("device").GetString())} | وضعیت: {H(job.GetProperty("status").GetString())}</p><h3>گزارش پذیرش و عیب‌یابی</h3><p>وضعیت دستگاه: {H(job.GetProperty("power_state").GetString())}</p><p>وضعیت فیزیکی: {H(string.Join("، ",physical))}</p><p>عیب اعلامی مشتری: {H(reported)}</p><p>موارد ثبت‌شده: {H(string.Join("، ",checks))}</p><p>تشخیص تعمیرکار: {H(diagnosis)}</p><p>مقایسه عیب‌ها: {H(comparison)}</p><h3>برآورد اولیه (غیرقطعی)</h3><p>قطعات: {estimateParts:N0} {H(currency)} | دستمزد: {estimateLabor:N0} {H(currency)} | جمع: {totalEstimate:N0} {H(currency)}</p><table><thead><tr><th>قطعه</th><th>تعداد</th><th>قیمت واحد</th><th>جمع</th></tr></thead><tbody>{rows}</tbody></table><div class='sum'>جمع قطعات مصرفی: {parts:N0} {H(currency)}<br>دستمزد: {labor:N0} {H(currency)}<br>تخفیف: {discount:N0} {H(currency)}<br><b>مبلغ نهایی: {total:N0} {H(currency)}</b><br>پرداخت: {paid:N0} {H(currency)}<br>مانده: {Math.Max(0,total-paid):N0} {H(currency)}</div><p>امضای مشتری: ............................ امضای فروشگاه: ............................</p><button onclick='window.print()'>چاپ / ذخیره PDF</button></body></html>";
        var path=AppDataPath("invoices",$"invoice_{id}.html");await File.WriteAllTextAsync(path,html,Encoding.UTF8);
        var pdf=AppDataPath("invoices",$"invoice_{id}.pdf");await OpenReportAsync(path,pdf);
    }

    private async Task ExportIntakeReportAsync(long id)
    {
        var job=await FindJobAsync(id);
        var physical=JsonArrayText(job,"physical_condition");var checks=JsonArrayText(job,"intake_checks");
        var lines=new List<string>{
            "گزارش پذیرش دستگاه | ShopManager",$"شماره پرونده: {job.GetProperty("order_code").GetString()}",
            $"تاریخ پذیرش: {job.GetProperty("created_at").GetString()}","",
            "مشخصات مشتری",$"نام: {job.GetProperty("customer_name").GetString()}",
            $"شماره تماس: {job.GetProperty("phone").GetString()}",$"آدرس: {job.GetProperty("address").GetString()}","",
            "مشخصات دستگاه",$"دستگاه: {job.GetProperty("device").GetString()}",
            $"وضعیت هنگام تحویل: {job.GetProperty("power_state").GetString()}",
            $"وضعیت پرونده: {job.GetProperty("status").GetString()}",
            $"عیب اعلامی مشتری: {job.GetProperty("problem").GetString()}",
            $"تشخیص اولیه تعمیرکار: {job.GetProperty("diagnosed_fault").GetString()}",
            $"برآورد اولیه قطعات: {job.GetProperty("estimate_parts").GetInt64():N0}",
            $"برآورد اولیه دستمزد: {job.GetProperty("estimate_labor").GetInt64():N0}","",
            "وضعیت فیزیکی و قطعات"
        };
        lines.AddRange(physical.Count>0?physical.Select(x=>"• "+x):new[]{"موردی ثبت نشده"});
        lines.Add("");lines.Add("موارد عیب و عملکرد");lines.AddRange(checks.Count>0?checks.Select(x=>"• "+x):new[]{"موردی ثبت نشده"});
        lines.Add("");lines.Add("امضای مشتری: ....................................");lines.Add("امضای تحویل‌گیرنده: ....................................");
        var html=$"<!doctype html><html lang='fa' dir='rtl'><meta charset='utf-8'><title>گزارش پذیرش {H(job.GetProperty("order_code").GetString())}</title><style>body{{font:16px Tahoma;direction:rtl;max-width:850px;margin:35px auto;line-height:2}}@media print{{button{{display:none}}}}</style><body><h1>{H(lines[0])}</h1>{string.Join("",lines.Skip(1).Select(line=>$"<p>{H(line)}</p>"))}<button onclick='window.print()'>چاپ / ذخیره PDF</button></body></html>";
        var code=$"intake_{id}";
        var htmlPath=AppDataPath("Archive","IntakeReports",$"{code}.html");
        await File.WriteAllTextAsync(htmlPath,html,Encoding.UTF8);
        var reportText=string.Join("\n",lines);
        var visual=new TextBlock{Text=reportText,FontFamily=new System.Windows.Media.FontFamily("Tahoma"),FontSize=22,TextAlignment=TextAlignment.Right,FlowDirection=FlowDirection.RightToLeft,Foreground=new SolidColorBrush(Color.FromRgb(23,38,61)),Background=Brushes.White,Padding=new Thickness(70),TextWrapping=TextWrapping.Wrap,Width=1240};
        visual.Measure(new Size(1240,double.PositiveInfinity));var height=Math.Max(1754,(int)Math.Ceiling(visual.DesiredSize.Height));visual.Arrange(new Rect(0,0,1240,height));
        var bitmap=new RenderTargetBitmap(1240,height,96,96,PixelFormats.Pbgra32);bitmap.Render(visual);
        var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));
        var pngPath=AppDataPath("Archive","IntakeReports",$"{code}.png");using(var stream=File.Create(pngPath))encoder.Save(stream);
        var pdfPath=AppDataPath("Archive","IntakeReports",$"{code}.pdf");await OpenReportAsync(htmlPath,pdfPath);
    }

    private static List<string> JsonArrayText(JsonElement obj,string key)
    {
        if(!obj.TryGetProperty(key,out var value)||value.ValueKind!=JsonValueKind.String)return new();
        try{using var document=JsonDocument.Parse(value.GetString()??"[]");return document.RootElement.EnumerateArray().Where(x=>x.ValueKind==JsonValueKind.String).Select(x=>x.GetString()??"").Where(x=>x.Length>0).ToList();}
        catch{return new();}
    }

    private async void Backups_Click(object sender,RoutedEventArgs e)
    {
        SetRecordsMode();
        using var response=await _http.GetAsync("local/backups");response.EnsureSuccessStatusCode();
        using var doc=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        PageTitle.Text="پشتیبان‌گیری";PageSubtitle.Text="نسخه‌های پشتیبان تأییدشده";ActionPanel.Children.Clear();
        RecordsGrid.ItemsSource=ToTable(doc.RootElement.GetProperty("backups")).DefaultView;
        AddAction("ساخت نسخه پشتیبان",async()=>{using var r=await _http.PostAsync("backups",null);r.EnsureSuccessStatusCode();await Backups_ClickAsync();});
        AddAction("بازیابی نسخه انتخاب‌شده",async()=>await RestoreBackupAsync());
    }
    private async Task RestoreBackupAsync()
    {
        var row=RecordsGrid.SelectedItem as DataRowView??throw new InvalidOperationException("ابتدا نسخه پشتیبان را انتخاب کنید.");
        var filename=row["filename"].ToString()??"";
        if(MessageBox.Show($"پایگاه داده از نسخه «{filename}» بازیابی شود؟ ابتدا یک نسخه ایمنی از اطلاعات فعلی ساخته می‌شود.","تأیید بازیابی",MessageBoxButton.YesNo,MessageBoxImage.Warning)!=MessageBoxResult.Yes)return;
        await _account.EnsureFreshAsync(_http);
        using var response=await _http.PostAsync($"local/backups/{Uri.EscapeDataString(filename)}/restore",null);
        var body=await response.Content.ReadAsStringAsync();response.EnsureSuccessStatusCode();
        using var result=JsonDocument.Parse(body);
        MessageBox.Show($"بازیابی انجام شد. نسخه ایمنی: {result.RootElement.GetProperty("safety_backup").GetString()}","ShopManager");
        await DashboardAsync();
    }

    private async Task Backups_ClickAsync()
    {
        using var response=await _http.GetAsync("local/backups");response.EnsureSuccessStatusCode();
        using var doc=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        RecordsGrid.ItemsSource=ToTable(doc.RootElement.GetProperty("backups")).DefaultView;
    }
    private async void Devices_Click(object sender,RoutedEventArgs e)
    {
        SetRecordsMode();
        using var response=await _http.GetAsync("local/devices");response.EnsureSuccessStatusCode();
        using var doc=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        PageTitle.Text="دستگاه‌های متصل";PageSubtitle.Text="مدیریت دسترسی دستگاه‌ها";ActionPanel.Children.Clear();
        RecordsGrid.ItemsSource=ToTable(doc.RootElement.GetProperty("devices")).DefaultView;
        AddAction("لغو دسترسی دستگاه انتخاب‌شده",async()=>await RevokeDeviceAsync());
    }

    private void AddAction(string title,Func<Task> action)
    {
        var button=new Button{Content=title,Padding=new Thickness(16,10,16,10)};
        button.Click+=async(_,_)=>{try{await action();}catch(Exception ex){MessageBox.Show(ex.Message,"خطا",MessageBoxButton.OK,MessageBoxImage.Warning);}};
        ActionPanel.Children.Add(button);
    }

    private async Task EditCustomerAsync()
    {
        if(!await RequirePasswordAsync())return;
        var row=RecordsGrid.SelectedItem as DataRowView??throw new InvalidOperationException("ابتدا مشتری را انتخاب کنید.");
        var dialog=new CustomerEditorDialog(
            "ویرایش مشتری",
            row["first_name"].ToString()??"",
            row["last_name"].ToString()??"",
            row["phone"].ToString()??"",
            row["address"].ToString()??"",
            row["notes"].ToString()??"") { Owner=this };
        if(dialog.ShowDialog()!=true)return;
        await RunOperationAsync(new{kind="customer_update",@ref=Guid.NewGuid().ToString(),operation_id=Guid.NewGuid().ToString(),customer_id=Convert.ToInt64(row["id"]),first_name=dialog.FirstName,last_name=dialog.LastName,phone=dialog.Phone,address=dialog.Address,notes=dialog.Notes});
        await LoadCustomersWithActionsAsync();
    }
    private async Task DeleteCustomerAsync()
    {
        if(!await RequirePasswordAsync())return;
        var row=RecordsGrid.SelectedItem as DataRowView??throw new InvalidOperationException("ابتدا مشتری را انتخاب کنید.");
        if(MessageBox.Show("مشتری حذف شود؟ فقط مشتری بدون پرونده قابل حذف است.","تأیید",MessageBoxButton.YesNo)!=MessageBoxResult.Yes)return;
        await RunOperationAsync(new{kind="customer_delete",@ref=Guid.NewGuid().ToString(),operation_id=Guid.NewGuid().ToString(),customer_id=Convert.ToInt64(row["id"])});
        await LoadAsync("مشتریان","مدیریت پرونده مشتریان","customers");
        AddAction("ثبت مشتری",async()=>await AddCustomerAsync());AddAction("ویرایش مشتری",async()=>await EditCustomerAsync());AddAction("حذف مشتری",async()=>await DeleteCustomerAsync());
    }

    private async Task LoadCustomersWithActionsAsync()
    {
        await LoadAsync("مشتریان","مدیریت پرونده مشتریان","customers");
        AddAction("ثبت مشتری",async()=>await AddCustomerAsync());
        AddAction("ویرایش مشتری",async()=>await EditCustomerAsync());
        AddAction("حذف مشتری",async()=>await DeleteCustomerAsync());
    }

    private async Task AddCustomerAsync()
    {
        var dialog=new CustomerEditorDialog("ثبت مشتری") { Owner=this };
        if(dialog.ShowDialog()!=true)return;
        await RunOperationAsync(new{kind="customer",@ref=Guid.NewGuid().ToString(),operation_id=Guid.NewGuid().ToString(),first_name=dialog.FirstName,last_name=dialog.LastName,phone=dialog.Phone,address=dialog.Address,notes=dialog.Notes});
        await LoadCustomersWithActionsAsync();
    }

    private async Task AddItemAsync()
    {
        var name=PromptText("نام کالا","ثبت کالا");if(string.IsNullOrWhiteSpace(name))return;
        var sku=PromptText("کد کالا (اختیاری)","ثبت کالا");
        var qty=ReadLong("موجودی اولیه","0");var cost=ReadLong("قیمت خرید","0");var price=ReadLong("قیمت فروش","0");
        await RunOperationAsync(new{kind="item",@ref=Guid.NewGuid().ToString(),operation_id=Guid.NewGuid().ToString(),sku,name,qty,cost,price});
        await LoadAsync("انبار و کالا","مدیریت موجودی قطعات","items");AddAction("ثبت کالای جدید",async()=>await AddItemAsync());AddAction("افزایش موجودی",async()=>await RestockAsync());
    }

    private async Task RestockAsync()
    {
        var row=RecordsGrid.SelectedItem as DataRowView??throw new InvalidOperationException("ابتدا یک کالا را انتخاب کنید.");
        var qty=ReadLong("تعداد ورودی","1");if(qty<=0)throw new InvalidOperationException("تعداد باید مثبت باشد.");
        await RunOperationAsync(new{kind="stock_receipt",@ref=Guid.NewGuid().ToString(),operation_id=Guid.NewGuid().ToString(),item_id=Convert.ToInt64(row["id"]),qty,reason="افزایش موجودی از ویندوز"});
        await LoadAsync("انبار و کالا","مدیریت موجودی قطعات","items");AddAction("ثبت کالای جدید",async()=>await AddItemAsync());AddAction("افزایش موجودی",async()=>await RestockAsync());
    }

    private string? PickDeviceModel()
    {
        var catalogPath=Path.Combine(AppContext.BaseDirectory,"device_catalog.json");
        if(!File.Exists(catalogPath))throw new FileNotFoundException("فهرست مدل دستگاه‌ها پیدا نشد.",catalogPath);
        using var catalog=JsonDocument.Parse(File.ReadAllText(catalogPath));
        var categories=catalog.RootElement.EnumerateObject().Select(x=>x.Name).ToList();
        var category=new ComboBox{Margin=new Thickness(5),MinWidth=280,ItemsSource=categories,SelectedIndex=0};
        var brand=new ComboBox{Margin=new Thickness(5),MinWidth=280};
        var model=new ComboBox{Margin=new Thickness(5),MinWidth=280,IsEditable=true};
        var search=new TextBox{Margin=new Thickness(5),MinWidth=280};
        var custom=new TextBox{Margin=new Thickness(5),MinWidth=280};
        var panel=new StackPanel{Margin=new Thickness(12)};
        panel.Children.Add(new TextBlock{Text="نوع دستگاه"});panel.Children.Add(category);
        panel.Children.Add(new TextBlock{Text="برند"});panel.Children.Add(brand);
        panel.Children.Add(new TextBlock{Text="جست‌وجوی مدل"});panel.Children.Add(search);
        panel.Children.Add(new TextBlock{Text="مدل موجود در فهرست"});panel.Children.Add(model);
        panel.Children.Add(new TextBlock{Text="یا مدل دلخواه را وارد کنید"});panel.Children.Add(custom);
        var buttons=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Center};
        var ok=new Button{Content="انتخاب",Width=100,IsDefault=true};var cancel=new Button{Content="انصراف",Width=100,IsCancel=true};
        buttons.Children.Add(ok);buttons.Children.Add(cancel);panel.Children.Add(buttons);
        var dialog=new Window{Title="انتخاب مدل دستگاه",Content=panel,SizeToContent=SizeToContent.WidthAndHeight,WindowStartupLocation=WindowStartupLocation.CenterOwner,Owner=this,ResizeMode=ResizeMode.NoResize};
        void LoadBrands(){
            if(category.SelectedItem is not string selected)return;
            var names=catalog.RootElement.GetProperty(selected).EnumerateObject().Select(x=>x.Name).OrderBy(x=>x,StringComparer.OrdinalIgnoreCase).ToList();
            brand.ItemsSource=names;brand.SelectedIndex=names.Count>0?0:-1;
        }
        void LoadModels(){
            if(category.SelectedItem is not string selected||brand.SelectedItem is not string maker)return;
            var models=catalog.RootElement.GetProperty(selected).GetProperty(maker).EnumerateArray().Select(x=>x.GetString()??"").Where(x=>x.Contains(search.Text,StringComparison.OrdinalIgnoreCase)).ToList();
            model.ItemsSource=models;if(models.Count>0)model.SelectedIndex=0;
        }
        category.SelectionChanged+=(_,_)=>LoadBrands();
        brand.SelectionChanged+=(_,_)=>LoadModels();
        search.TextChanged+=(_,_)=>LoadModels();
        LoadBrands();
        ok.Click+=(_,_)=>{if(!string.IsNullOrWhiteSpace(custom.Text)||!string.IsNullOrWhiteSpace(model.Text))dialog.DialogResult=true;};
        if(dialog.ShowDialog()!=true)return null;
        var selectedModel=string.IsNullOrWhiteSpace(custom.Text)?model.Text:custom.Text.Trim();
        var selectedBrand=brand.SelectedItem?.ToString()??"";
        return string.Join(" ",new[]{selectedBrand,selectedModel}.Where(x=>!string.IsNullOrWhiteSpace(x)));
    }

    private sealed record CustomerOption(long Id,string Display);    private async Task<long?> PickCustomerAsync()
    {
        await RefreshSnapshotAsync();
        var options=_snapshot!.RootElement.GetProperty("customers").EnumerateArray()
            .Select(x=>new CustomerOption(x.GetProperty("id").GetInt64(),$"{x.GetProperty("name").GetString()} | {x.GetProperty("phone").GetString()}")).ToList();
        if(options.Count==0)throw new InvalidOperationException("ابتدا یک مشتری ثبت کنید.");
        var picker=new ComboBox{ItemsSource=options,DisplayMemberPath="Display",SelectedIndex=0,MinWidth=340,Margin=new Thickness(10)};
        var ok=new Button{Content="انتخاب مشتری",Width=130,IsDefault=true,Margin=new Thickness(8)};
        var panel=new StackPanel{Margin=new Thickness(12)};
        panel.Children.Add(new TextBlock{Text="مشتری پرونده را انتخاب کنید."});panel.Children.Add(picker);panel.Children.Add(ok);
        var dialog=new Window{Title="انتخاب مشتری",Content=panel,SizeToContent=SizeToContent.WidthAndHeight,WindowStartupLocation=WindowStartupLocation.CenterOwner,Owner=this,ResizeMode=ResizeMode.NoResize};
        ok.Click+=(_,_)=>dialog.DialogResult=true;
        return dialog.ShowDialog()==true?(picker.SelectedItem as CustomerOption)?.Id:null;
    }

    private async Task AddJobAsync()
    {
        var customerId=await PickCustomerAsync();if(customerId is null)return;
        var device=PickDeviceModel();if(string.IsNullOrWhiteSpace(device))return;
        var reported=PromptText("عیب اعلامی مشتری","پذیرش");
        var jobRef=Guid.NewGuid().ToString();
        await RunOperationAsync(new{kind="job",@ref=jobRef,operation_id=Guid.NewGuid().ToString(),customer_id=customerId.Value,device,reported,power_state="ثبت نشده",checks=Array.Empty<string>(),physical_conditions=Array.Empty<string>()});
        await LoadJobsWithActionsAsync();
        foreach(var entry in RecordsGrid.Items)
            if(entry is DataRowView row&&row.Row.Table.Columns.Contains("client_ref")&&row["client_ref"].ToString()==jobRef){RecordsGrid.SelectedItem=row;break;}
        if(RecordsGrid.SelectedItem is DataRowView)await EditIntakeAsync();
    }

    private sealed record IntakeFormData(string Reported,string Diagnosis,long EstimateParts,long EstimateLabor,string Power,string[] Checks,string[] Physical);
    private IntakeFormData? ShowIntakeDialog(JsonElement job)
    {
        var reported=new TextBox{Text=job.GetProperty("problem").GetString()??"",Margin=new Thickness(5),MinWidth=600};
        var diagnosis=new TextBox{Text=job.GetProperty("diagnosed_fault").GetString()??"",Margin=new Thickness(5),MinWidth=600};
        var parts=new TextBox{Text=job.GetProperty("estimate_parts").GetInt64().ToString(),Margin=new Thickness(5),Width=180};
        var labor=new TextBox{Text=job.GetProperty("estimate_labor").GetInt64().ToString(),Margin=new Thickness(5),Width=180};
        var power=new ComboBox{Margin=new Thickness(5),Width=180,ItemsSource=new[]{"","روشن","خاموش"}};
        var currentPower=job.GetProperty("power_state").GetString()??"";power.SelectedItem=currentPower=="ثبت نشده"?"":currentPower;
        var faultOptions=new[]{"روشن نمی‌شود","شارژ نمی‌شود","باتری ضعیف","شکستگی نمایشگر","مشکل تاچ","خرابی دوربین","مشکل صدا/میکروفون","آنتن‌دهی/سیم‌کارت","آب‌خوردگی","خرابی دکمه‌ها","مشکل نرم‌افزاری","خرابی سوکت شارژ","شکستگی بدنه","سایر"};
        var physicalOptions=new[]{"شکستگی نمایشگر","ترک‌خوردگی قاب","شکستگی قاب/بدنه","آسیب‌دیدگی سوکت شارژ","آثار رطوبت یا آب‌خوردگی","خط‌وخش یا فرورفتگی","باتری مفقود","سیم‌کارت مفقود","کارت حافظه مفقود","خشاب سیم‌کارت مفقود","درب پشت مفقود","درپوش باتری مفقود","شارژر مفقود","کابل USB مفقود","لوازم جانبی مفقود","قلم لمسی مفقود","پیچ یا قطعه بدنه مفقود","سایر نقص‌ها"};
        var keypadOptions=new[]{"چراغ‌قوه","بلندتر","کمتر","کلید چپ","جهت بالا","کلید راست","جهت چپ","OK","جهت راست","جهت پایین","بازگشت","منو","تماس","پایان تماس","پاک‌کردن","1","2","3","4","5","6","7","8","9","*","0","#"};
        var existingChecks=JsonArrayText(job,"intake_checks");var existingPhysical=JsonArrayText(job,"physical_condition");
        var faultBoxes=faultOptions.Select(name=>new CheckBox{Content=name,Margin=new Thickness(8),IsChecked=existingChecks.Contains(name)}).ToList();
        var physicalBoxes=physicalOptions.Select(name=>new CheckBox{Content=name,Margin=new Thickness(8),IsChecked=existingPhysical.Contains(name)}).ToList();
        var keypadBoxes=keypadOptions.Select(name=>new CheckBox{Content=name,Margin=new Thickness(6),IsChecked=existingChecks.Contains("دکمه: "+name)}).ToList();
        var faultPanel=new WrapPanel();foreach(var box in faultBoxes)faultPanel.Children.Add(box);
        var physicalPanel=new WrapPanel();foreach(var box in physicalBoxes)physicalPanel.Children.Add(box);
        var keypadPanel=new WrapPanel{Visibility=faultBoxes.First(x=>(string)x.Content=="خرابی دکمه‌ها").IsChecked==true?Visibility.Visible:Visibility.Collapsed};
        foreach(var box in keypadBoxes)keypadPanel.Children.Add(box);
        faultBoxes.First(x=>(string)x.Content=="خرابی دکمه‌ها").Checked+=(_,_)=>keypadPanel.Visibility=Visibility.Visible;
        faultBoxes.First(x=>(string)x.Content=="خرابی دکمه‌ها").Unchecked+=(_,_)=>keypadPanel.Visibility=Visibility.Collapsed;
        var other=new TextBox{Text=string.Join("، ",existingPhysical.Where(x=>!physicalOptions.Contains(x))),Margin=new Thickness(5),MinWidth=600};
        var content=new StackPanel{Margin=new Thickness(12)};
        void AddLabel(string label,UIElement control){content.Children.Add(new TextBlock{Text=label,FontWeight=FontWeights.SemiBold,Margin=new Thickness(5,9,5,2)});content.Children.Add(control);}
        AddLabel("عیب اعلامی مشتری",reported);AddLabel("تشخیص تعمیرکار",diagnosis);
        var moneyPanel=new WrapPanel();moneyPanel.Children.Add(new TextBlock{Text="برآورد قطعات",VerticalAlignment=VerticalAlignment.Center});moneyPanel.Children.Add(parts);moneyPanel.Children.Add(new TextBlock{Text="برآورد دستمزد",VerticalAlignment=VerticalAlignment.Center});moneyPanel.Children.Add(labor);
        AddLabel("برآورد اولیه (تومان)",moneyPanel);AddLabel("وضعیت دستگاه هنگام تحویل",power);
        AddLabel("چک‌لیست عیب‌ها",faultPanel);AddLabel("دکمه‌های معیوب گوشی دکمه‌ای",keypadPanel);
        AddLabel("وضعیت فیزیکی و قطعات",physicalPanel);AddLabel("شرح سایر موارد",other);
        var buttons=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Center};
        var save=new Button{Content="ذخیره پذیرش",Width=130,IsDefault=true,Margin=new Thickness(8)};var cancel=new Button{Content="انصراف",Width=100,IsCancel=true,Margin=new Thickness(8)};
        buttons.Children.Add(save);buttons.Children.Add(cancel);content.Children.Add(buttons);
        var dialog=new Window{Title="فرم کامل پذیرش و عیب‌یابی",Content=new ScrollViewer{Content=content,VerticalScrollBarVisibility=ScrollBarVisibility.Auto},Width=850,Height=720,WindowStartupLocation=WindowStartupLocation.CenterOwner,Owner=this};
        save.Click+=(_,_)=>{if(!long.TryParse(NormalizeDigits(parts.Text).Replace(",","").Replace("٬",""),out var p)||p<0||!long.TryParse(NormalizeDigits(labor.Text).Replace(",","").Replace("٬",""),out var l)||l<0){MessageBox.Show("مبالغ باید عدد صحیح نامنفی باشند.");return;}dialog.DialogResult=true;};
        if(dialog.ShowDialog()!=true)return null;
        var checks=faultBoxes.Where(x=>x.IsChecked==true).Select(x=>x.Content.ToString()??"").ToList();
        checks.AddRange(keypadBoxes.Where(x=>x.IsChecked==true).Select(x=>"دکمه: "+x.Content));
        var physical=physicalBoxes.Where(x=>x.IsChecked==true).Select(x=>x.Content.ToString()??"").ToList();
        if(!string.IsNullOrWhiteSpace(other.Text))physical.Add(other.Text.Trim());
        return new IntakeFormData(reported.Text.Trim(),diagnosis.Text.Trim(),long.Parse(NormalizeDigits(parts.Text).Replace(",","").Replace("٬","")),long.Parse(NormalizeDigits(labor.Text).Replace(",","").Replace("٬","")),power.SelectedItem?.ToString()??"",checks.Distinct().ToArray(),physical.Distinct().ToArray());
    }

    private async Task EditIntakeAsync()
    {
        var row=RecordsGrid.SelectedItem as DataRowView??throw new InvalidOperationException("ابتدا پرونده را انتخاب کنید.");
        var id=Convert.ToInt64(row["id"]);var job=await FindJobAsync(id);
        var form=ShowIntakeDialog(job);if(form is null)return;
        await RunOperationAsync(new{kind="job_intake",@ref=Guid.NewGuid().ToString(),operation_id=Guid.NewGuid().ToString(),job_id=id,reported=form.Reported,diagnosis=form.Diagnosis,estimate_parts=form.EstimateParts,estimate_labor=form.EstimateLabor,power_state=form.Power,checks=form.Checks,physical_conditions=form.Physical});
        await ExportIntakeReportAsync(id);
        await LoadJobsWithActionsAsync();
    }
    private sealed record ItemOption(long Id,string Display,int Available);
    private async Task<ItemOption?> PickItemAsync()
    {
        await RefreshSnapshotAsync();
        var options=_snapshot!.RootElement.GetProperty("items").EnumerateArray()
            .Select(x=>new ItemOption(x.GetProperty("id").GetInt64(),$"{x.GetProperty("sku").GetString()} | {x.GetProperty("name").GetString()} | موجودی {x.GetProperty("qty").GetInt32()}",x.GetProperty("qty").GetInt32())).ToList();
        if(options.Count==0)throw new InvalidOperationException("هیچ کالایی در انبار ثبت نشده است.");
        var picker=new ComboBox{ItemsSource=options,DisplayMemberPath="Display",SelectedIndex=0,MinWidth=420,Margin=new Thickness(10)};
        var ok=new Button{Content="انتخاب کالا",Width=130,IsDefault=true,Margin=new Thickness(8)};
        var panel=new StackPanel{Margin=new Thickness(12)};panel.Children.Add(picker);panel.Children.Add(ok);
        var dialog=new Window{Title="انتخاب قطعه از انبار",Content=panel,SizeToContent=SizeToContent.WidthAndHeight,WindowStartupLocation=WindowStartupLocation.CenterOwner,Owner=this,ResizeMode=ResizeMode.NoResize};
        ok.Click+=(_,_)=>dialog.DialogResult=true;
        return dialog.ShowDialog()==true?picker.SelectedItem as ItemOption:null;
    }

    private async Task ConsumeItemsAsync()
    {
        var row=RecordsGrid.SelectedItem as DataRowView??throw new InvalidOperationException("ابتدا پرونده را انتخاب کنید.");
        var item=await PickItemAsync();if(item is null)return;
        var qty=ReadLong("تعداد مصرف", "1");
        if(qty<=0||qty>item.Available)throw new InvalidOperationException($"تعداد باید بین ۱ و {item.Available} باشد.");
        await RunOperationAsync(new{kind="consume",@ref=Guid.NewGuid().ToString(),operation_id=Guid.NewGuid().ToString(),job_id=Convert.ToInt64(row["id"]),items=new[]{new{item_id=item.Id,qty}}});
        await LoadJobsWithActionsAsync();
    }
    private async Task EditJobAsync()
    {
        if(!await RequirePasswordAsync())return;
        var row=RecordsGrid.SelectedItem as DataRowView??throw new InvalidOperationException("ابتدا پرونده را انتخاب کنید.");
        var device=PromptText("مدل دستگاه","ویرایش پرونده",row["device"].ToString()??"");
        var problem=PromptText("شرح عیب","ویرایش پرونده",row["problem"].ToString()??"");
        var notes=PromptText("یادداشت","ویرایش پرونده",row["notes"].ToString()??"");
        await RunOperationAsync(new{kind="job_update",@ref=Guid.NewGuid().ToString(),operation_id=Guid.NewGuid().ToString(),job_id=Convert.ToInt64(row["id"]),device,problem,notes});
        await LoadJobsWithActionsAsync();
    }
    private async Task DeleteJobAsync()
    {
        if(!await RequirePasswordAsync())return;
        var row=RecordsGrid.SelectedItem as DataRowView??throw new InvalidOperationException("ابتدا پرونده را انتخاب کنید.");
        if(MessageBox.Show("پرونده حذف شود؟ قطعات مصرف‌شده به انبار برمی‌گردند.","تأیید",MessageBoxButton.YesNo)!=MessageBoxResult.Yes)return;
        await RunOperationAsync(new{kind="job_delete",@ref=Guid.NewGuid().ToString(),operation_id=Guid.NewGuid().ToString(),job_id=Convert.ToInt64(row["id"])});
        await LoadJobsWithActionsAsync();
    }
    private async Task LoadJobsWithActionsAsync()
    {
        await LoadAsync("پرونده‌های تعمیر","پذیرش و پیگیری تعمیرات","jobs");
        AddAction("ثبت پذیرش",async()=>await AddJobAsync());AddAction("جزئیات پذیرش",async()=>await EditIntakeAsync());
        AddAction("گزارش پذیرش",async()=>await ExportIntakeReportAsync(Convert.ToInt64((RecordsGrid.SelectedItem as DataRowView??throw new InvalidOperationException("ابتدا پرونده را انتخاب کنید."))["id"])));
        AddAction("مصرف قطعات",async()=>await ConsumeItemsAsync());AddAction("ویرایش پرونده",async()=>await EditJobAsync());
        AddAction("حذف پرونده",async()=>await DeleteJobAsync());AddAction("تغییر وضعیت",async()=>await ChangeJobStatusAsync());AddAction("ثبت پرداخت",async()=>await RecordPaymentAsync());
    }

    private async Task ChangeJobStatusAsync()
    {
        var row=RecordsGrid.SelectedItem as DataRowView??throw new InvalidOperationException("ابتدا پرونده را انتخاب کنید.");
        var status=PromptText("وضعیت جدید: در انتظار / در حال تعمیر / تکمیل شده / تحویل شده","تغییر وضعیت","در حال تعمیر");
        if(string.IsNullOrWhiteSpace(status))return;
        await RunOperationAsync(new{kind="job_status",@ref=Guid.NewGuid().ToString(),operation_id=Guid.NewGuid().ToString(),job_id=Convert.ToInt64(row["id"]),status});
        await LoadAsync("پرونده‌های تعمیر","پذیرش و پیگیری تعمیرات","jobs");AddAction("ثبت پذیرش",async()=>await AddJobAsync());AddAction("تغییر وضعیت",async()=>await ChangeJobStatusAsync());AddAction("ثبت پرداخت",async()=>await RecordPaymentAsync());
    }

    private async Task RecordPaymentAsync()
    {
        var row=RecordsGrid.SelectedItem as DataRowView??throw new InvalidOperationException("ابتدا پرونده را انتخاب کنید.");
        var paid=ReadLong("مبلغ پرداخت‌شده تا این لحظه",row["paid"].ToString()??"0");
        await RunOperationAsync(new{kind="job_save",@ref=Guid.NewGuid().ToString(),operation_id=Guid.NewGuid().ToString(),job_id=Convert.ToInt64(row["id"]),labor=Convert.ToInt64(row["labor"]),discount=Convert.ToInt64(row["discount"]),status=row["status"].ToString(),paid});
        await LoadAsync("پرونده‌های تعمیر","پذیرش و پیگیری تعمیرات","jobs");AddAction("ثبت پذیرش",async()=>await AddJobAsync());AddAction("تغییر وضعیت",async()=>await ChangeJobStatusAsync());AddAction("ثبت پرداخت",async()=>await RecordPaymentAsync());
    }

    private async Task RevokeDeviceAsync()
    {
        var row=RecordsGrid.SelectedItem as DataRowView??throw new InvalidOperationException("ابتدا دستگاه را انتخاب کنید.");
        if(MessageBox.Show("دسترسی این دستگاه لغو شود؟","تأیید",MessageBoxButton.YesNo)!=MessageBoxResult.Yes)return;
        using var response=await _http.PostAsync($"local/devices/{row["id"]}/revoke",null);response.EnsureSuccessStatusCode();
        Devices_Click(this,new RoutedEventArgs());
    }

    private string PromptText(string prompt,string title,string defaultValue="")
    {
        var input=new TextBox { Text=defaultValue, MinWidth=300, Margin=new Thickness(10), Padding=new Thickness(8), FlowDirection=FlowDirection.RightToLeft };
        var ok=new Button { Content="تأیید", Width=90, IsDefault=true, Margin=new Thickness(6) };
        var cancel=new Button { Content="انصراف", Width=90, IsCancel=true, Margin=new Thickness(6) };
        var buttons=new StackPanel { Orientation=Orientation.Horizontal, HorizontalAlignment=HorizontalAlignment.Center };
        buttons.Children.Add(ok); buttons.Children.Add(cancel);
        var panel=new StackPanel { Margin=new Thickness(12) };
        panel.Children.Add(new TextBlock { Text=prompt, Margin=new Thickness(8), TextAlignment=TextAlignment.Right });
        panel.Children.Add(input); panel.Children.Add(buttons);
        var dialog=new Window { Title=title, Content=panel, SizeToContent=SizeToContent.WidthAndHeight, WindowStartupLocation=WindowStartupLocation.CenterOwner, Owner=this, ResizeMode=ResizeMode.NoResize, FlowDirection=FlowDirection.RightToLeft };
        ok.Click+=(_,_)=>dialog.DialogResult=true;
        dialog.Loaded+=(_,_)=>{input.Focus();input.SelectAll();};
        return dialog.ShowDialog()==true?input.Text:"";
    }

    private string PromptPassword(string prompt,string title)
    {
        var box=new PasswordBox{Margin=new Thickness(12),MinWidth=280,Padding=new Thickness(8)};
        var ok=new Button{Content="تأیید",Width=90,IsDefault=true,Margin=new Thickness(8)};
        var cancel=new Button{Content="انصراف",Width=90,IsCancel=true,Margin=new Thickness(8)};
        var buttons=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Center};
        buttons.Children.Add(ok);buttons.Children.Add(cancel);
        var panel=new StackPanel{Margin=new Thickness(12)};
        panel.Children.Add(new TextBlock{Text=prompt,Margin=new Thickness(8)});
        panel.Children.Add(box);panel.Children.Add(buttons);
        var dialog=new Window{Title=title,Content=panel,SizeToContent=SizeToContent.WidthAndHeight,WindowStartupLocation=WindowStartupLocation.CenterOwner,Owner=this,ResizeMode=ResizeMode.NoResize};
        ok.Click+=(_,_)=>dialog.DialogResult=true;
        return dialog.ShowDialog()==true?box.Password:"";
    }

    private static string NormalizeDigits(string value)
    {
        var chars=value.ToCharArray();
        for(var i=0;i<chars.Length;i++){
            if(chars[i]>='۰'&&chars[i]<='۹')chars[i]=(char)('0'+chars[i]-'۰');
            else if(chars[i]>='٠'&&chars[i]<='٩')chars[i]=(char)('0'+chars[i]-'٠');
        }
        return new string(chars);
    }

    private static long ReadLong(string prompt,string initial)
    {
        var value=NormalizeDigits(PromptText(prompt,"ShopManager",initial)).Replace(",","").Replace("٬","");
        if(!long.TryParse(value,out var result)||result<0)throw new InvalidOperationException("مقدار عددی نامعتبر است.");
        return result;
    }
}