using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

namespace DangerouslyOffline.Launcher;

/// <summary>MP-10 self-registration dialog. Loads the server's choices through the pinned client, registers, and returns the result;
/// the caller saves the remote profile. The password lives only in the PasswordBoxes and a char array that is cleared after use.</summary>
public partial class RegisterWindow : Window
{
    private readonly DispatcherTimer retryTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private RegistrationOptions? options;
    private CancellationTokenSource? operation;
    private bool closed, updatingFields, preview, registering;
    private DateTime retryAt;
    private string? gender;

    public RegistrationResult? Result { get; private set; }
    /// <summary>The normalised address and pin the registration used.</summary>
    public string Address { get; private set; } = "";
    public string Pin { get; private set; } = "";

    public RegisterWindow(string address, string pin)
    {
        InitializeComponent();
        MaxHeight = Math.Min(MaxHeight, SystemParameters.WorkArea.Height - 24);
        AddressBox.Text = address; PinBox.Text = pin;
        AddressBox.TextChanged += (_, _) => Invalidate(); PinBox.TextChanged += (_, _) => Invalidate();
        retryTimer.Tick += (_, _) => UpdateRetry();
        Closed += (_, _) => { closed = true; retryTimer.Stop(); operation?.Cancel(); PasswordInput.Clear(); PasswordRepeat.Clear(); };
        Loaded += (_, _) => (string.IsNullOrWhiteSpace(address) ? AddressBox : string.IsNullOrWhiteSpace(pin) ? PinBox : (Control)LoadButton).Focus();
    }

    private void Invalidate()
    {
        if (updatingFields || options is null) return;
        options = null; FormPanel.Visibility = Visibility.Collapsed; RegisterButton.IsEnabled = false;
        Status("Адрес или отпечаток изменён. Нажмите «Подключиться» ещё раз.");
    }

    private void Status(string text) => StatusText.Text = text;

    private void SetBusy(bool busy, string? text = null)
    {
        LoadButton.IsEnabled = AddressBox.IsEnabled = PinBox.IsEnabled = FormPanel.IsEnabled = !busy;
        RegisterButton.IsEnabled = !busy && options?.Open == true && DateTime.UtcNow >= retryAt;
        if (text is not null) Status(text);
    }

    private async void LoadClicked(object sender, RoutedEventArgs e)
    {
        if (operation is not null || preview) return;
        var (address, pin) = RemoteRegistration.Normalize(AddressBox.Text, PinBox.Text);
        updatingFields = true; AddressBox.Text = address; PinBox.Text = pin; updatingFields = false;
        options = null; FormPanel.Visibility = Visibility.Collapsed;
        operation = new(); SetBusy(true, "Подключение к серверу…");
        try
        {
            var loaded = await RemoteRegistration.GetOptionsAsync(address, pin, operation.Token);
            if (closed) return;
            Address = address; Pin = pin;
            if (!loaded.Open) { Status("Регистрация на этом сервере закрыта. Попросите владельца сервера открыть её."); return; }
            ShowOptions(loaded);
            Status("Сервер подключён, сертификат совпал. Заполните данные командира.");
        }
        catch (RegistrationException error) { if (!closed) Status(error.Message); }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (!closed) Status("Не удалось получить данные регистрации: " + error.GetType().Name + "."); }
        finally { operation?.Dispose(); operation = null; if (!closed) SetBusy(false); }
    }

    private void ShowOptions(RegistrationOptions loaded)
    {
        options = loaded;
        InvitePanel.Visibility = loaded.InviteRequired ? Visibility.Visible : Visibility.Collapsed;
        NameHint.Text = $"{loaded.NameMinLength}–{loaded.NameMaxLength} символов: буквы, цифры, пробел и . _ ' -; начинается и заканчивается буквой или цифрой.";
        PasswordLabel.Text = $"Пароль (от {loaded.PasswordMinLength} до {Math.Min(loaded.PasswordMaxLength, 1024)} символов)";
        GenderPanel.Children.Clear();
        gender = loaded.Genders.Contains(gender ?? "", StringComparer.Ordinal) ? gender : loaded.Genders.FirstOrDefault();
        foreach (var value in loaded.Genders)
        {
            var button = new ToggleButton { Content = value switch { "M" => "Мужской", "F" => "Женский", _ => value }, Tag = value,
                Style = (Style)FindResource("Segment"), IsChecked = value == gender, Margin = new Thickness(0, 0, 6, 0) };
            button.Click += (_, _) => { gender = (string)button.Tag; foreach (ToggleButton other in GenderPanel.Children) other.IsChecked = (string)other.Tag == gender; };
            GenderPanel.Children.Add(button);
        }
        ShipBox.ItemsSource = loaded.Ships; ShipBox.SelectedItem = loaded.Ships.FirstOrDefault(s => s.Available);
        StartBox.ItemsSource = loaded.Starts; StartBox.SelectedItem = loaded.Starts.FirstOrDefault(s => s.Available);
        CreditsText.Text = loaded.StartingCredits is { } credits
            ? "Стартовый капитал: " + credits.ToString("N0", CultureInfo.GetCultureInfo("ru-RU")) + " кр. Прогресса нет: новый командир." : "Новый командир без прогресса.";
        FormPanel.Visibility = Visibility.Visible;
    }

    private async void RegisterClicked(object sender, RoutedEventArgs e)
    {
        if (operation is not null || options is not { Open: true } current || preview) return;
        var password = Chars(PasswordInput);
        var repeat = Chars(PasswordRepeat);
        bool same;
        try { same = password.AsSpan().SequenceEqual(repeat); }
        finally { Array.Clear(repeat); }
        if (!same) { Array.Clear(password); Status("Пароли не совпадают."); PasswordRepeat.Focus(); return; }
        var request = new RegistrationRequest
        {
            Email = EmailBox.Text, Password = password, CommanderName = NameBox.Text, Gender = gender ?? "",
            StartId = (StartBox.SelectedItem as RegistrationChoice)?.Id ?? "", ShipId = (ShipBox.SelectedItem as RegistrationChoice)?.Id ?? "",
            InviteCode = current.InviteRequired ? InviteBox.Text : null
        };
        if (RemoteRegistration.Validate(request, current) is { } invalid) { request.Dispose(); Status(invalid); return; }
        operation = new(); registering = true; CloseButton.IsEnabled = false; SetBusy(true, "Регистрация…");
        try
        {
            Result = await RemoteRegistration.RegisterAsync(Address, Pin, request, operation.Token);
            if (closed) return;
            PasswordInput.Clear(); PasswordRepeat.Clear();
            registering = false; // Before DialogResult: closing is refused while a register call is in flight.
            DialogResult = true;
        }
        catch (RegistrationException error) when (!closed)
        {
            Status(error.Message);
            if (error.Failure == RegistrationFailure.RateLimited) { retryAt = DateTime.UtcNow.AddSeconds(Math.Max(1, error.RetryAfterSeconds ?? 10)); retryTimer.Start(); UpdateRetry(); }
            (error.Failure switch
            {
                RegistrationFailure.InviteRejected => InviteBox, RegistrationFailure.Duplicate => NameBox,
                RegistrationFailure.PinMismatch => PinBox, _ => (Control?)null
            })?.Focus();
        }
        catch (Exception error) when (error is OperationCanceledException or RegistrationException) { }
        catch (Exception error) { if (!closed) Status("Регистрация не завершена: " + error.GetType().Name + ". Аккаунт мог быть создан."); }
        finally { request.Dispose(); operation?.Dispose(); operation = null; registering = false; if (!closed) { CloseButton.IsEnabled = true; SetBusy(false); } }
    }

    private void UpdateRetry()
    {
        var left = (int)Math.Ceiling((retryAt - DateTime.UtcNow).TotalSeconds);
        if (left > 0) { RegisterButton.Content = $"Повторить через {left} с"; RegisterButton.IsEnabled = false; return; }
        retryTimer.Stop(); RegisterButton.Content = "Зарегистрировать"; SetBusy(operation is not null);
    }

    /// <summary>Copies the PasswordBox's secure string into a char array the caller clears; no managed string is created here.</summary>
    private static char[] Chars(PasswordBox box)
    {
        using SecureString secure = box.SecurePassword;
        var pointer = Marshal.SecureStringToGlobalAllocUnicode(secure);
        try { var chars = new char[secure.Length]; Marshal.Copy(pointer, chars, 0, chars.Length); return chars; }
        finally { Marshal.ZeroFreeGlobalAllocUnicode(pointer); }
    }

    private void CancelClicked(object sender, RoutedEventArgs e) => Close();
    private void WindowClosing(object? sender, CancelEventArgs e)
    {
        // Once the registration body may be on its way, the reply must not be dropped: the account could exist without a profile.
        if (registering) { e.Cancel = true; Status("Дождитесь ответа сервера: регистрация уже отправлена."); return; }
        operation?.Cancel();
    }

    /// <summary>Render-only fixture (--self-check … register): shows a filled form without any network call.</summary>
    internal void PreparePreview(RegistrationOptions sample)
    {
        preview = true; Address = AddressBox.Text; Pin = PinBox.Text;
        ShowOptions(sample);
        InviteBox.Text = "приглашение-от-владельца"; EmailBox.Text = "pilot@example.invalid"; NameBox.Text = "Jameson";
        Status("Сервер подключён, сертификат совпал. Заполните данные командира.");
        RegisterButton.IsEnabled = true;
    }
}
