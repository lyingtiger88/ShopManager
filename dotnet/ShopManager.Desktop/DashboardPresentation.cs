using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace ShopManager.Desktop;

public partial class MainWindow
{
    private DataTable? _dashboardTable;
    private bool _loadingDashboard;
    private string _dashboardStatus = "all";
    private string _dashboardSearch = "";

    private async Task RenderDashboardAsync()
    {
        await RefreshSnapshotAsync();
        _loadingDashboard = true;
        try
        {
            var root = _snapshot!.RootElement;
            var jobs = root.GetProperty("jobs").EnumerateArray().Select(x => x.Clone()).ToList();
            var customers = root.GetProperty("customers").GetArrayLength();
            var items = root.GetProperty("items").EnumerateArray().Select(x => x.Clone()).ToList();
            var jobItems = root.GetProperty("job_items").EnumerateArray().Select(x => x.Clone()).ToList();
            var stockLog = root.GetProperty("stock_log").EnumerateArray().Select(x => x.Clone()).ToList();

            var currency = "تومان";
            using (var settingsResponse = await _http.GetAsync("local/settings"))
            {
                settingsResponse.EnsureSuccessStatusCode();
                using var settings = JsonDocument.Parse(await settingsResponse.Content.ReadAsStringAsync());
                if (settings.RootElement.TryGetProperty("currency", out var currencyValue))
                    currency = currencyValue.GetString() ?? currency;
            }

            var partsByJob = jobItems.GroupBy(x => Long(x, "job_id"))
                .ToDictionary(g => g.Key, g => g.Sum(x => Long(x, "qty") * Long(x, "unit_price")));
            long totalReceivable = 0;
            foreach (var job in jobs)
            {
                var id = Long(job, "id");
                var parts = partsByJob.GetValueOrDefault(id);
                totalReceivable += Math.Max(0, parts + Long(job, "labor") - Long(job, "discount") - Long(job, "paid"));
            }

            var active = jobs.Count(x => !IsClosed(Status(x)));
            var pending = jobs.Count(x => Status(x) == "در انتظار");
            var repairing = jobs.Count(x => Status(x) == "در حال تعمیر");
            var completed = jobs.Count(x => Status(x) == "تکمیل شده");
            var delivered = jobs.Count(x => Status(x) == "تحویل شده");
            var lowStock = items.Where(x => Long(x, "qty") <= 2).OrderBy(x => Long(x, "qty")).ToList();

            PageTitle.Text = "داشبورد";
            PageSubtitle.Text = "نمای زنده مشتریان، تعمیرات، موجودی و وضعیت مالی";
            DashboardPanel.Visibility = Visibility.Visible;
            RecordsGrid.Visibility = Visibility.Collapsed;
            SummaryCardsPanel.Children.Clear();
            AddMetricCard("پرونده‌های فعال", active.ToString("N0", Fa()), "وضعیت‌های باز", "#315EBD");
            AddMetricCard("در انتظار", pending.ToString("N0", Fa()), "نیازمند بررسی", "#B7791F");
            AddMetricCard("در حال تعمیر", repairing.ToString("N0", Fa()), "در حال انجام", "#2876A8");
            AddMetricCard("تکمیل‌شده", completed.ToString("N0", Fa()), "آماده تعیین تکلیف", "#26845B");
            AddMetricCard("تحویل‌شده", delivered.ToString("N0", Fa()), "پرونده‌های بسته", "#68778B");
            AddMetricCard("مطالبات باقی‌مانده", $"{totalReceivable:N0} {currency}", "بر اساس فاکتورهای ثبت‌شده", "#A45A38");

            DashboardStatusFilter.Items.Clear();
            DashboardStatusFilter.Items.Add(new ComboBoxItem { Content = "همه وضعیت‌ها", Tag = "all" });
            foreach (var status in jobs.Select(Status).Where(x => x.Length > 0).Distinct().OrderBy(x => x))
                DashboardStatusFilter.Items.Add(new ComboBoxItem { Content = status, Tag = status });
            DashboardStatusFilter.SelectedIndex = 0;
            _dashboardStatus = "all";
            _dashboardSearch = "";
            DashboardSearchBox.Text = "";

            _dashboardTable = new DataTable();
            _dashboardTable.Columns.Add("Id", typeof(long));
            _dashboardTable.Columns.Add("OrderCode", typeof(string));
            _dashboardTable.Columns.Add("Customer", typeof(string));
            _dashboardTable.Columns.Add("Phone", typeof(string));
            _dashboardTable.Columns.Add("Device", typeof(string));
            _dashboardTable.Columns.Add("Problem", typeof(string));
            _dashboardTable.Columns.Add("Status", typeof(string));
            _dashboardTable.Columns.Add("Created", typeof(string));
            _dashboardTable.Columns.Add("Total", typeof(string));
            _dashboardTable.Columns.Add("SearchText", typeof(string));

            foreach (var job in jobs)
            {
                var id = Long(job, "id");
                var customer = Text(job, "customer_name");
                var phone = Text(job, "phone");
                var device = Text(job, "device");
                var problem = Text(job, "problem");
                var status = Status(job);
                var code = Text(job, "order_code");
                var parts = partsByJob.GetValueOrDefault(id);
                var total = Math.Max(0, parts + Long(job, "labor") - Long(job, "discount"));
                var row = _dashboardTable.NewRow();
                row["Id"] = id;
                row["OrderCode"] = code;
                row["Customer"] = customer;
                row["Phone"] = phone;
                row["Device"] = device;
                row["Problem"] = problem;
                row["Status"] = status;
                row["Created"] = PersianDate(Text(job, "created_at"));
                row["Total"] = $"{total:N0} {currency}";
                row["SearchText"] = $"{code} {customer} {phone} {device} {problem} {status}";
                _dashboardTable.Rows.Add(row);
            }

            DashboardRepairsGrid.ItemsSource = _dashboardTable.DefaultView;
            ApplyDashboardFilters();
            DashboardRepairCount.Text = $"{jobs.Count:N0} پرونده".Replace(",", "٬");

            var lowTable = new DataTable();
            lowTable.Columns.Add("Name");
            lowTable.Columns.Add("Sku");
            lowTable.Columns.Add("Qty");
            foreach (var item in lowStock)
                lowTable.Rows.Add(Text(item, "name"), Text(item, "sku"), Long(item, "qty").ToString("N0", Fa()));
            LowStockGrid.ItemsSource = lowTable.DefaultView;
            LowStockCount.Text = $"{lowStock.Count:N0} قلم".Replace(",", "٬");

            RecentActivityPanel.Children.Clear();
            var activities = new List<(DateTime Sort, string Title, string Description, string Time)>();
            foreach (var job in jobs.Take(100))
            {
                var created = Text(job, "created_at");
                activities.Add((ParseDate(created), "ثبت پرونده تعمیر",
                    $"{Text(job, "order_code")} | {Text(job, "customer_name")} | {Text(job, "device")}",
                    PersianDate(created)));
            }
            foreach (var movement in stockLog.Take(100))
            {
                var created = Text(movement, "created_at");
                var change = Long(movement, "change_qty");
                var action = change < 0 ? "مصرف قطعه" : "ورود موجودی";
                activities.Add((ParseDate(created), action,
                    $"{Text(movement, "item_name")} | {Math.Abs(change).ToString("N0", Fa())} عدد | {Text(movement, "reason")}",
                    PersianDate(created)));
            }
            foreach (var activity in activities.OrderByDescending(x => x.Sort).Take(7))
                AddActivity(activity.Title, activity.Description, activity.Time);

            AddAction("پذیرش دستگاه جدید", async () => await AddJobAsync());
            AddAction("ثبت مشتری", async () => await AddCustomerAsync());
            AddAction("افزودن قطعه", async () => await AddItemAsync());
            AddAction("مشاهده همه تعمیرات", async () => await Jobs_ClickAsync());

            FooterStatus.Text = $"داده‌ها از دیتابیس اصلی خوانده شد | {jobs.Count:N0} پرونده، {items.Count:N0} کالا، {customers:N0} مشتری";
            SubscriptionStatus.Text = await _account.StatusTextAsync(_http);
        }
        finally
        {
            _loadingDashboard = false;
        }
    }

    private async Task Jobs_ClickAsync()
    {
        await LoadJobsWithActionsAsync();
    }

    private void SetRecordsMode()
    {
        DashboardPanel.Visibility = Visibility.Collapsed;
        RecordsGrid.Visibility = Visibility.Visible;
    }

    private void ApplyDashboardFilters()
    {
        if (_dashboardTable is null) return;
        var view = _dashboardTable.DefaultView;
        var clauses = new List<string>();
        if (_dashboardStatus != "all")
            clauses.Add($"[Status] = '{_dashboardStatus.Replace("'", "''")}'");
        view.RowFilter = string.Join(" AND ", clauses);
        var search = _dashboardSearch.Trim();
        var count = 0;
        foreach (DataRowView row in view)
        {
            var visible = search.Length == 0 || Convert.ToString(row["SearchText"])?.Contains(search, StringComparison.CurrentCultureIgnoreCase) == true;
            row.Row.BeginEdit();
            row.Row["SearchText"] = Convert.ToString(row["SearchText"]);
            row.Row.EndEdit();
            if (visible) count++;
        }
        DashboardRepairCount.Text = $"{count:N0} مورد".Replace(",", "٬");
        var collection = CollectionViewSource.GetDefaultView(DashboardRepairsGrid.ItemsSource);
        collection.Filter = item =>
        {
            if (item is not DataRowView row) return true;
            return search.Length == 0 || Convert.ToString(row["SearchText"])?.Contains(search, StringComparison.CurrentCultureIgnoreCase) == true;
        };
        collection.Refresh();
    }

    private void DashboardSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loadingDashboard) return;
        _dashboardSearch = DashboardSearchBox.Text;
        ApplyDashboardFilters();
    }

    private void DashboardStatusFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingDashboard || DashboardStatusFilter.SelectedItem is not ComboBoxItem item) return;
        _dashboardStatus = item.Tag?.ToString() ?? "all";
        ApplyDashboardFilters();
    }

    private async void RefreshDashboard_Click(object sender, RoutedEventArgs e)
    {
        try { await DashboardAsync(); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "خطای بروزرسانی", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private async void DashboardDetail_Click(object sender, RoutedEventArgs e)
    {
        if (DashboardRepairsGrid.SelectedItem is not DataRowView row)
        {
            MessageBox.Show("ابتدا یک پرونده را از جدول انتخاب کنید.", "ShopManager", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var id = Convert.ToInt64(row["Id"]);
        await LoadJobsWithActionsAsync();
        foreach (var entry in RecordsGrid.Items)
        {
            if (entry is DataRowView record && record.Row.Table.Columns.Contains("id") && Convert.ToInt64(record["id"]) == id)
            {
                RecordsGrid.SelectedItem = record;
                RecordsGrid.ScrollIntoView(record);
                break;
            }
        }
    }

    private void AddMetricCard(string title, string value, string note, string accent)
    {
        var card = new Border
        {
            Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(227, 231, 238)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(13, 12, 13, 11),
            Margin = new Thickness(4, 0, 4, 0),
            MinHeight = 104
        };
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = title, FontSize = 11, Foreground = new SolidColorBrush(Color.FromRgb(112, 126, 146)) });
        stack.Children.Add(new TextBlock { Text = value, FontSize = 21, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(accent)!), Margin = new Thickness(0, 8, 0, 3), TextTrimming = TextTrimming.CharacterEllipsis });
        stack.Children.Add(new TextBlock { Text = note, FontSize = 10, Foreground = new SolidColorBrush(Color.FromRgb(145, 155, 169)), TextTrimming = TextTrimming.CharacterEllipsis });
        card.Child = stack;
        SummaryCardsPanel.Children.Add(card);
    }

    private void AddActivity(string title, string description, string time)
    {
        var border = new Border { BorderBrush = new SolidColorBrush(Color.FromRgb(235, 238, 243)), BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(2, 8, 2, 8) };
        var stack = new StackPanel();
        var header = new DockPanel();
        header.Children.Add(new TextBlock { Text = title, FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(48, 64, 86)) });
        var stamp = new TextBlock { Text = time, FontSize = 9, Foreground = new SolidColorBrush(Color.FromRgb(139, 149, 164)), HorizontalAlignment = HorizontalAlignment.Left };
        DockPanel.SetDock(stamp, Dock.Left);
        header.Children.Add(stamp);
        stack.Children.Add(header);
        stack.Children.Add(new TextBlock { Text = description, FontSize = 10, Foreground = new SolidColorBrush(Color.FromRgb(112, 126, 146)), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) });
        border.Child = stack;
        RecentActivityPanel.Children.Add(border);
    }

    private static bool IsClosed(string status) => status is "تکمیل شده" or "تحویل شده";
    private static string Status(JsonElement row) => Text(row, "status");
    private static string Text(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" :
        row.TryGetProperty(name, out value) && value.ValueKind != JsonValueKind.Null ? value.ToString() : "";
    private static long Long(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.TryGetInt64(out var number) ? number : 0;
    private static CultureInfo Fa() => CultureInfo.GetCultureInfo("fa-IR");
    private static DateTime ParseDate(string value) =>
        DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var parsed) ? parsed : DateTime.MinValue;
    private static string PersianDate(string value)
    {
        var date = ParseDate(value);
        if (date == DateTime.MinValue) return value;
        var calendar = new PersianCalendar();
        return $"{calendar.GetYear(date):0000}/{calendar.GetMonth(date):00}/{calendar.GetDayOfMonth(date):00}";
    }
}
