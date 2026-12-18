using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ShopManager.Desktop;

internal sealed class CustomerEditorDialog : Window
{
    private readonly TextBox _firstName = Field();
    private readonly TextBox _lastName = Field();
    private readonly TextBox _phone = Field();
    private readonly TextBox _address = Field();
    private readonly TextBox _notes = Field();

    public string FirstName => _firstName.Text.Trim();
    public string LastName => _lastName.Text.Trim();
    public string Phone => _phone.Text.Trim();
    public string Address => _address.Text.Trim();
    public string Notes => _notes.Text.Trim();

    public CustomerEditorDialog(string title, string firstName = "", string lastName = "", string phone = "", string address = "", string notes = "")
    {
        Title = title;
        Width = 480;
        SizeToContent = SizeToContent.Height;
        MinHeight = 430;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FlowDirection = FlowDirection.RightToLeft;
        Background = Brushes.White;
        FontFamily = new FontFamily("Segoe UI");
        _firstName.Text = firstName;
        _lastName.Text = lastName;
        _phone.Text = phone;
        _address.Text = address;
        _notes.Text = notes;

        var root = new StackPanel { Margin = new Thickness(22) };
        root.Children.Add(new TextBlock { Text = title, FontSize = 21, FontWeight = FontWeights.SemiBold, Foreground = Brush("#24344C"), Margin = new Thickness(0, 0, 0, 18) });
        root.Children.Add(Label("نام *")); root.Children.Add(_firstName);
        root.Children.Add(Label("نام خانوادگی *")); root.Children.Add(_lastName);
        root.Children.Add(Label("شماره تماس *")); root.Children.Add(_phone);
        root.Children.Add(Label("آدرس (اختیاری)")); root.Children.Add(_address);
        root.Children.Add(Label("یادداشت (اختیاری)")); root.Children.Add(_notes);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 18, 0, 0) };
        var save = new Button { Content = "ثبت اطلاعات", Width = 120, Padding = new Thickness(12, 9, 12, 9), Margin = new Thickness(4), Background = Brush("#315EBD"), Foreground = Brushes.White, BorderThickness = new Thickness(0), IsDefault = true };
        var cancel = new Button { Content = "انصراف", Width = 90, Padding = new Thickness(12, 9, 12, 9), Margin = new Thickness(4), IsCancel = true };
        save.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(FirstName) || string.IsNullOrWhiteSpace(LastName) || string.IsNullOrWhiteSpace(Phone))
            {
                MessageBox.Show(this, "نام، نام خانوادگی و شماره تماس الزامی هستند.", "اطلاعات ناقص", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            DialogResult = true;
        };
        actions.Children.Add(save);
        actions.Children.Add(cancel);
        root.Children.Add(actions);
        Content = root;
    }

    private static TextBlock Label(string text) => new() { Text = text, Margin = new Thickness(2, 9, 2, 4), Foreground = Brush("#526176"), FontSize = 12 };
    private static TextBox Field() => new() { Height = 36, Padding = new Thickness(9, 6, 9, 6), BorderBrush = Brush("#DCE2EB"), BorderThickness = new Thickness(1), FlowDirection = FlowDirection.RightToLeft, FontSize = 13 };
    private static SolidColorBrush Brush(string color) => new((Color)ColorConverter.ConvertFromString(color)!);
}
