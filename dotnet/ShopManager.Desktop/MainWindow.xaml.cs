using System.Data;
using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.VisualBasic;

namespace ShopManager.Desktop;

public partial class MainWindow : Window
{
    private readonly HttpClient _http = new() { BaseAddress = new Uri("http://127.0.0.1:8765/"), Timeout = TimeSpan.FromSeconds(8) };
    private Process? _serverProcess;
    private bool _ownsServer;
    private JsonDocument? _snapshot;

    public MainWindow()
    {
        InitializeComponent();
        Loaded += async (_, _) => await StartAsync();
        Closed += (_, _) => { if (_ownsServer && _serverProcess is { HasExited: false }) _serverProcess.Kill(true); _http.Dispose(); };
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
        var dll=Path.Combine(AppContext.BaseDirectory,"server","ShopManager.Server.dll");
        if(!File.Exists(dll)) throw new FileNotFoundException("فایل سرویس .NET پیدا نشد.",dll);
        _serverProcess=Process.Start(new ProcessStartInfo("dotnet",$"\"{dll}\"")
        { UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=Path.GetDirectoryName(dll)! });
        _ownsServer=_serverProcess is not null;
    }

    private async Task<JsonDocument> SnapshotAsync()
    {
        using var response=await _http.GetAsync("local/snapshot"); response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    private async Task RunOperationAsync(object operation)
    {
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
        await RefreshSnapshotAsync();
        PageTitle.Text="داشبورد";PageSubtitle.Text="نمای کلی اطلاعات سیستم اصلی";ActionPanel.Children.Clear();
        var root=_snapshot!.RootElement;
        var customers=root.GetProperty("customers").GetArrayLength();
        var items=root.GetProperty("items").GetArrayLength();
        var jobs=root.GetProperty("jobs").GetArrayLength();
        var panel=new StackPanel { Orientation=Orientation.Horizontal };
        foreach(var (label,value) in new[]{("مشتریان",customers),("کالاها",items),("پرونده‌ها",jobs)})
            panel.Children.Add(new Border { Background=(Brush)new BrushConverter().ConvertFrom("#172B43")!,CornerRadius=new CornerRadius(10),Padding=new Thickness(24),Margin=new Thickness(5),Child=new StackPanel { Children={new TextBlock{Text=label,Foreground=Brushes.LightSteelBlue},new TextBlock{Text=value.ToString(),FontSize=30,FontWeight=FontWeights.Bold,Foreground=Brushes.White}}}});
        ActionPanel.Children.Add(panel);
        RecordsGrid.ItemsSource=ToTable(root.GetProperty("jobs")).DefaultView;
        FooterStatus.Text="اطلاعات از پایگاه داده اصلی خوانده شد.";
    }

    private async Task LoadAsync(string title,string subtitle,string collection)
    {
        await RefreshSnapshotAsync();ShowTable(title,subtitle,collection);
    }

    private async void Dashboard_Click(object sender,RoutedEventArgs e)=>await DashboardAsync();
    private async void Customers_Click(object sender,RoutedEventArgs e)
    {
        await LoadAsync("مشتریان","مدیریت پرونده مشتریان","customers");
        AddAction("ثبت مشتری",async()=>await AddCustomerAsync());
    }
    private async void Inventory_Click(object sender,RoutedEventArgs e)
    {
        await LoadAsync("انبار و کالا","مدیریت موجودی قطعات","items");
        AddAction("ثبت کالای جدید",async()=>await AddItemAsync());
        AddAction("افزایش موجودی",async()=>await RestockAsync());
    }
    private async void Jobs_Click(object sender,RoutedEventArgs e)
    {
        await LoadAsync("پرونده‌های تعمیر","پذیرش و پیگیری تعمیرات","jobs");
        AddAction("ثبت پذیرش",async()=>await AddJobAsync());
        AddAction("تغییر وضعیت",async()=>await ChangeJobStatusAsync());
        AddAction("ثبت پرداخت",async()=>await RecordPaymentAsync());
    }
    private async void Backups_Click(object sender,RoutedEventArgs e)
    {
        using var response=await _http.GetAsync("local/backups");response.EnsureSuccessStatusCode();
        using var doc=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        PageTitle.Text="پشتیبان‌گیری";PageSubtitle.Text="نسخه‌های پشتیبان تأییدشده";ActionPanel.Children.Clear();
        RecordsGrid.ItemsSource=ToTable(doc.RootElement.GetProperty("backups")).DefaultView;
        AddAction("ساخت نسخه پشتیبان",async()=>{using var r=await _http.PostAsync("backups",null);r.EnsureSuccessStatusCode();await Backups_ClickAsync();});
    }
    private async Task Backups_ClickAsync()
    {
        using var response=await _http.GetAsync("local/backups");response.EnsureSuccessStatusCode();
        using var doc=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        RecordsGrid.ItemsSource=ToTable(doc.RootElement.GetProperty("backups")).DefaultView;
    }
    private async void Devices_Click(object sender,RoutedEventArgs e)
    {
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

    private async Task AddCustomerAsync()
    {
        var first=Interaction.InputBox("نام مشتری","ثبت مشتری");
        if(string.IsNullOrWhiteSpace(first))return;
        var last=Interaction.InputBox("نام خانوادگی","ثبت مشتری");
        var phone=Interaction.InputBox("شماره تماس","ثبت مشتری");
        if(string.IsNullOrWhiteSpace(last)||string.IsNullOrWhiteSpace(phone))throw new InvalidOperationException("نام خانوادگی و شماره تماس الزامی هستند.");
        await RunOperationAsync(new{kind="customer",@@ref=Guid.NewGuid().ToString(),operation_id=Guid.NewGuid().ToString(),first_name=first,last_name=last,phone});
        await LoadAsync("مشتریان","مدیریت پرونده مشتریان","customers");AddAction("ثبت مشتری",async()=>await AddCustomerAsync());
    }

    private async Task AddItemAsync()
    {
        var name=Interaction.InputBox("نام کالا","ثبت کالا");if(string.IsNullOrWhiteSpace(name))return;
        var sku=Interaction.InputBox("کد کالا (اختیاری)","ثبت کالا");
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

    private async Task AddJobAsync()
    {
        var customerId=ReadLong("شناسه مشتری (از جدول مشتریان)","0");if(customerId<=0)throw new InvalidOperationException("شناسه مشتری معتبر نیست.");
        var device=Interaction.InputBox("مدل دستگاه","پذیرش");if(string.IsNullOrWhiteSpace(device))return;
        var reported=Interaction.InputBox("عیب اعلامی","پذیرش");
        await RunOperationAsync(new{kind="job",@ref=Guid.NewGuid().ToString(),operation_id=Guid.NewGuid().ToString(),customer_id=customerId,device,reported,power_state="ثبت نشده",checks=Array.Empty<string>(),physical_conditions=Array.Empty<string>()});
        await LoadAsync("پرونده‌های تعمیر","پذیرش و پیگیری تعمیرات","jobs");AddAction("ثبت پذیرش",async()=>await AddJobAsync());AddAction("تغییر وضعیت",async()=>await ChangeJobStatusAsync());AddAction("ثبت پرداخت",async()=>await RecordPaymentAsync());
    }

    private async Task ChangeJobStatusAsync()
    {
        var row=RecordsGrid.SelectedItem as DataRowView??throw new InvalidOperationException("ابتدا پرونده را انتخاب کنید.");
        var status=Interaction.InputBox("وضعیت جدید: در انتظار / در حال تعمیر / تکمیل شده / تحویل شده","تغییر وضعیت","در حال تعمیر");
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

    private static long ReadLong(string prompt,string initial)
    {
        var value=Interaction.InputBox(prompt,"ShopManager",initial);
        if(!long.TryParse(value.Replace(",","").Replace("٬",""),out var result)||result<0)throw new InvalidOperationException("مقدار عددی نامعتبر است.");
        return result;
    }
}
