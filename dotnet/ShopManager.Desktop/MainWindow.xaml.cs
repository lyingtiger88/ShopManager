using System.Data;
using System.Diagnostics;
using System.IO;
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
        await RefreshSnapshotAsync();
        var root=_snapshot!.RootElement;
        PageTitle.Text="گزارش‌ها";PageSubtitle.Text="گزارش‌های کلی فروشگاه و تعمیرگاه";ActionPanel.Children.Clear();
        var summary=new DataTable();summary.Columns.Add("شاخص");summary.Columns.Add("مقدار");
        summary.Rows.Add("تعداد مشتریان",root.GetProperty("customers").GetArrayLength());
        summary.Rows.Add("تعداد کالاها",root.GetProperty("items").GetArrayLength());
        summary.Rows.Add("تعداد پرونده‌ها",root.GetProperty("jobs").GetArrayLength());
        summary.Rows.Add("تعداد تراکنش‌های انبار",root.GetProperty("stock_log").GetArrayLength());
        summary.Rows.Add("تعداد قطعات مصرف‌شده",root.GetProperty("job_items").GetArrayLength());
        RecordsGrid.ItemsSource=summary.DefaultView;
    }
    private async Task ShowInvoiceAsync()
    {
        var row=RecordsGrid.SelectedItem as DataRowView??throw new InvalidOperationException("ابتدا پرونده را انتخاب کنید.");
        await RefreshSnapshotAsync();
        var id=Convert.ToInt64(row["id"]);
        long parts=0;
        foreach(var line in _snapshot!.RootElement.GetProperty("job_items").EnumerateArray())
            if(line.GetProperty("job_id").GetInt64()==id)
                parts+=line.GetProperty("qty").GetInt32()*line.GetProperty("unit_price").GetInt64();
        var labor=Convert.ToInt64(row["labor"]);var discount=Convert.ToInt64(row["discount"]);var paid=Convert.ToInt64(row["paid"]);
        var total=Math.Max(0,parts+labor-discount);
        MessageBox.Show($"مشتری: {row["customer_name"]}\nدستگاه: {row["device"]}\nقطعات مصرفی: {parts}\nدستمزد: {labor}\nتخفیف: {discount}\nجمع: {total}\nپرداخت: {paid}\nمانده: {Math.Max(0,total-paid)}","خلاصه فاکتور");
    }

    private async void Backups_Click(object sender,RoutedEventArgs e)
    {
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
        var row=RecordsGrid.SelectedItem as DataRowView??throw new InvalidOperationException("ابتدا مشتری را انتخاب کنید.");
        var id=Convert.ToInt64(row["id"]);
        var first=Interaction.InputBox("نام", "ویرایش مشتری",row["first_name"].ToString()??"");
        var last=Interaction.InputBox("نام خانوادگی","ویرایش مشتری",row["last_name"].ToString()??"");
        var phone=Interaction.InputBox("شماره تماس","ویرایش مشتری",row["phone"].ToString()??"");
        var address=Interaction.InputBox("آدرس","ویرایش مشتری",row["address"].ToString()??"");
        var notes=Interaction.InputBox("یادداشت","ویرایش مشتری",row["notes"].ToString()??"");
        if(string.IsNullOrWhiteSpace(first)||string.IsNullOrWhiteSpace(last)||string.IsNullOrWhiteSpace(phone))return;
        await RunOperationAsync(new{kind="customer_update",@ref=Guid.NewGuid().ToString(),operation_id=Guid.NewGuid().ToString(),customer_id=id,first_name=first,last_name=last,phone,address,notes});
        await LoadCustomersWithActionsAsync();
    }
    private async Task DeleteCustomerAsync()
    {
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
        var first=Interaction.InputBox("نام مشتری","ثبت مشتری");
        if(string.IsNullOrWhiteSpace(first))return;
        var last=Interaction.InputBox("نام خانوادگی","ثبت مشتری");
        var phone=Interaction.InputBox("شماره تماس","ثبت مشتری");
        if(string.IsNullOrWhiteSpace(last)||string.IsNullOrWhiteSpace(phone))throw new InvalidOperationException("نام خانوادگی و شماره تماس الزامی هستند.");
        await RunOperationAsync(new{kind="customer",@ref=Guid.NewGuid().ToString(),operation_id=Guid.NewGuid().ToString(),first_name=first,last_name=last,phone});
        await LoadCustomersWithActionsAsync();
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
        await LoadJobsWithActionsAsync();
    }

    private async Task EditIntakeAsync()
    {
        var row=RecordsGrid.SelectedItem as DataRowView??throw new InvalidOperationException("ابتدا پرونده را انتخاب کنید.");
        var id=Convert.ToInt64(row["id"]);
        var reported=Interaction.InputBox("عیب اعلامی مشتری","جزئیات پذیرش",row["problem"].ToString()??"");
        var diagnosis=Interaction.InputBox("تشخیص تعمیرکار","جزئیات پذیرش",row["diagnosed_fault"].ToString()??"");
        var parts=ReadLong("برآورد قطعات",""+row["estimate_parts"]);
        var labor=ReadLong("برآورد دستمزد",""+row["estimate_labor"]);
        var currentPower=row["power_state"].ToString()??"";if(currentPower=="ثبت نشده")currentPower="";
        var power=Interaction.InputBox("وضعیت دستگاه: روشن / خاموش (برای ثبت‌نشده خالی بگذارید)","جزئیات پذیرش",currentPower);
        var checks=Interaction.InputBox("چک‌لیست عیب‌ها (با ویرگول جدا کنید)","جزئیات پذیرش","");
        var physical=Interaction.InputBox("وضعیت فیزیکی و قطعات (با ویرگول جدا کنید)","جزئیات پذیرش","");
        await RunOperationAsync(new{kind="job_intake",@ref=Guid.NewGuid().ToString(),operation_id=Guid.NewGuid().ToString(),job_id=id,reported,diagnosis,estimate_parts=parts,estimate_labor=labor,power_state=power,checks=checks.Split(',',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries),physical_conditions=physical.Split(',',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries)});
        await LoadJobsWithActionsAsync();
    }
    private async Task ConsumeItemsAsync()
    {
        var row=RecordsGrid.SelectedItem as DataRowView??throw new InvalidOperationException("ابتدا پرونده را انتخاب کنید.");
        var itemId=ReadLong("شناسه کالا از جدول انبار","0");var qty=ReadLong("تعداد مصرف","1");
        if(itemId<=0||qty<=0)throw new InvalidOperationException("کالا و تعداد معتبر نیستند.");
        await RunOperationAsync(new{kind="consume",@ref=Guid.NewGuid().ToString(),operation_id=Guid.NewGuid().ToString(),job_id=Convert.ToInt64(row["id"]),items=new[]{new{item_id=itemId,qty}}});
        await LoadJobsWithActionsAsync();
    }
    private async Task EditJobAsync()
    {
        var row=RecordsGrid.SelectedItem as DataRowView??throw new InvalidOperationException("ابتدا پرونده را انتخاب کنید.");
        var device=Interaction.InputBox("مدل دستگاه","ویرایش پرونده",row["device"].ToString()??"");
        var problem=Interaction.InputBox("شرح عیب","ویرایش پرونده",row["problem"].ToString()??"");
        var notes=Interaction.InputBox("یادداشت","ویرایش پرونده",row["notes"].ToString()??"");
        await RunOperationAsync(new{kind="job_update",@ref=Guid.NewGuid().ToString(),operation_id=Guid.NewGuid().ToString(),job_id=Convert.ToInt64(row["id"]),device,problem,notes});
        await LoadJobsWithActionsAsync();
    }
    private async Task DeleteJobAsync()
    {
        var row=RecordsGrid.SelectedItem as DataRowView??throw new InvalidOperationException("ابتدا پرونده را انتخاب کنید.");
        if(MessageBox.Show("پرونده حذف شود؟ قطعات مصرف‌شده به انبار برمی‌گردند.","تأیید",MessageBoxButton.YesNo)!=MessageBoxResult.Yes)return;
        await RunOperationAsync(new{kind="job_delete",@ref=Guid.NewGuid().ToString(),operation_id=Guid.NewGuid().ToString(),job_id=Convert.ToInt64(row["id"])});
        await LoadJobsWithActionsAsync();
    }
    private async Task LoadJobsWithActionsAsync()
    {
        await LoadAsync("پرونده‌های تعمیر","پذیرش و پیگیری تعمیرات","jobs");
        AddAction("ثبت پذیرش",async()=>await AddJobAsync());AddAction("جزئیات پذیرش",async()=>await EditIntakeAsync());
        AddAction("مصرف قطعات",async()=>await ConsumeItemsAsync());AddAction("ویرایش پرونده",async()=>await EditJobAsync());
        AddAction("حذف پرونده",async()=>await DeleteJobAsync());AddAction("تغییر وضعیت",async()=>await ChangeJobStatusAsync());AddAction("ثبت پرداخت",async()=>await RecordPaymentAsync());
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
