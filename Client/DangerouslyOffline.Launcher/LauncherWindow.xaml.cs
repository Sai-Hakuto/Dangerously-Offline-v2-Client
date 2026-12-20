using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DangerouslyOffline.Launcher;

public partial class LauncherWindow : Window
{
    private enum ViewState { Idle, Checking, Blocked, Ready, Starting, Running, Stopping, Stopped, ExitError, StopFailed }
    private readonly string profilePath;
    private readonly bool renderOnly;
    private readonly ObservableCollection<ProfileEditor> profiles = [];
    private readonly ObservableCollection<LaunchCheckItem> checks = [];
    private readonly LauncherSession session = new();
    private readonly Stopwatch elapsed = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private ProfileEditor? editor;
    private ViewState state;
    private LaunchCheck? lastCheck;
    private CancellationTokenSource? operation;
    private Task operationTask = Task.CompletedTask;
    private bool closingRequested, allowClose;
    private long generation;

    public LauncherWindow(string profilePath, bool renderOnly = false)
    {
        this.profilePath = profilePath; this.renderOnly = renderOnly;
        InitializeComponent();
        CheckList.ItemsSource = checks; ProfileList.ItemsSource = profiles;
        timer.Tick += (_, _) => UpdateTransportProgress();
        session.Output += line => OnUi(() => Append(line));
        session.Exited += code => OnUi(() => { elapsed.Stop(); SetState(code == 0 ? ViewState.Stopped : ViewState.ExitError, code == 0 ? null : "Код выхода: " + code); });
        SystemEvents.UserPreferenceChanged += PreferenceChanged;
        Closed += (_, _) => { timer.Stop(); SystemEvents.UserPreferenceChanged -= PreferenceChanged; };
        try { foreach (var profile in ProfileStore.Load(profilePath)) profiles.Add(new(profile)); }
        catch (Exception error) { Append("Не удалось прочитать профили: " + error.Message); }
        if (profiles.Count == 0) profiles.Add(new(new() { Name = "Offline", BuildDirectory = AppContext.BaseDirectory }));
        ProfileList.SelectedIndex = 0; SetState(ViewState.Idle);
    }

    private void PreferenceChanged(object sender, UserPreferenceChangedEventArgs args)
        => OnUi(() => { BpTheme.Apply(Application.Current.Resources); SetState(state); });
    private void OnUi(Action action)
    {
        if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished) Dispatcher.BeginInvoke(action);
    }
    private void ProfileSelected(object sender, SelectionChangedEventArgs e)
    {
        if (editor is not null) editor.PropertyChanged -= EditorChanged;
        ServerPassword.Clear();
        editor = ProfileList.SelectedItem as ProfileEditor;
        if (editor is null) return;
        MainPanel.DataContext = editor; editor.PropertyChanged += EditorChanged;
        lastCheck = null; ResetChecks(); RefreshEditor(); SetState(ViewState.Idle);
        PilotSaveFolderBox.Text = ProfileRepository.PeekPilotSaveFolder(ProfilesDirectory, editor.Name) ?? "";
    }
    /// <summary>The folder of profiles.json: its launcher-state.json holds the journals folder per profile, shared with the web launcher.</summary>
    private string ProfilesDirectory => Path.GetDirectoryName(Path.GetFullPath(profilePath))!;
    /// <summary>The profile as checked and started: the editor's values plus the journals folder saved in launcher-state.json.</summary>
    private LaunchProfile CurrentProfile() => editor!.Value with { PilotSaveFolder = ProfileRepository.PeekPilotSaveFolder(ProfilesDirectory, editor.Name) };
    /// <summary>«Сохранение пилота»: saves the typed journals folder for this profile (empty = the default folder) and reads it (read-only).</summary>
    private async void PilotSaveCheckClicked(object sender, RoutedEventArgs e)
    {
        if (renderOnly || editor is null) return;
        try
        {
            var typed = PilotSaveFolderBox.Text.Trim();
            var folder = typed.Length == 0 ? null : PilotSaves.NormalizeChosenFolder(typed);
            ProfileRepository.WritePilotSaveFolder(ProfilesDirectory, editor.Name, folder);
            PilotSaveFolderBox.Text = folder ?? "";
            var result = await PilotSaves.ScanAsync(CurrentProfile());
            Append(result.Describe());
            lastCheck = null; ResetChecks(); RefreshEditor();
        }
        catch (Exception error) when (error is ArgumentException or IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException)
        { Append(error.Message); }
    }
    private void EditorChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ProfileEditor.Initials) or nameof(ProfileEditor.ModeLabel)) return;
        lastCheck = null; ResetChecks(); RefreshEditor();
        if (operation is null && !session.Active) SetState(ViewState.Idle);
    }
    private void RefreshEditor()
    {
        if (editor is null) return;
        var p = editor.Value;
        ProfileModeTitle.Text=editor.Remote ? "УДАЛЁННОЕ СОЛО" : "ОФЛАЙН-ПРОФИЛЬ";
        RemoteFields.Visibility=editor.Remote ? Visibility.Visible : Visibility.Collapsed;
        LocalIdentity.Visibility=LocalRules.Visibility=editor.Remote ? Visibility.Collapsed : Visibility.Visible;
        if (!editor.Remote) ServerPassword.Clear();
        DataHint.Text=editor.Remote ? "Сохранения, данные мира и правила находятся на сервере. Пароль действует только на этот запуск."
            : "Данные заранее размещаются внутри рабочей папки. Сохранения не импортируются и не восстанавливаются.";
        OpenMode.IsChecked = p.EngineerAccess == "open"; SimpleMode.IsChecked = p.EngineerAccess == "simplified"; MissionsMode.IsChecked = p.EngineerAccess == "missions"; ProgressionMode.IsChecked = p.EngineerAccess == "progression"; FaithfulMode.IsChecked = p.EngineerAccess == "faithful"; EasyMode.IsChecked = p.EngineerAccess == "easy";
        InviteQuantityPanel.Visibility=p.EngineerAccess=="missions"?Visibility.Visible:Visibility.Collapsed;
        HeaderMeta.Text = (string.IsNullOrWhiteSpace(p.Account) ? "Аккаунт не выбран" : p.Account) + "  ·  "
            + (lastCheck?.Build is {} b ? "Сборка " + b.Revision[..Math.Min(8,b.Revision.Length)] : "Сборка не проверена") + "  ·  4 набора данных";
        if(editor.Remote) HeaderMeta.Text="Соло на сервере · "+editor.Email;
        string PathText(string path) => string.IsNullOrWhiteSpace(path) ? "Набор данных не выбран" : path;
        bool Passed(string id) => checks.Any(c=>c.Id==id&&c.Status==LaunchCheckState.Passed);
        AssetList.ItemsSource = new[]
        {
            new { Key="EconomyPack", Title="Пакет экономики", Path=PathText(p.EconomyPack), Icon=(Geometry)FindResource("BoxIcon"), Verified=Passed("data"), Badge="Читается" },
            new { Key="ReferencePrices", Title="Справочные цены", Path=PathText(p.ReferencePrices), Icon=(Geometry)FindResource("TagIcon"), Verified=Passed("data"), Badge="Читается" },
            new { Key="EngineeringRecipes", Title="Рецепты инженеров", Path=PathText(p.EngineeringRecipes), Icon=(Geometry)FindResource("WrenchIcon"), Verified=Passed("data"), Badge="Читается" },
            new { Key="PinnedStarsystems", Title="Закреплённые системы", Path=PathText(p.PinnedStarsystems), Icon=(Geometry)FindResource("StarIcon"), Verified=Passed("pins"), Badge="SHA ✓" }
        };
    }
    private void ResetChecks()
    {
        checks.Clear();
        foreach (var item in LaunchCheckItem.Pending(editor?.Remote==true)) checks.Add(item);
        UpdateCount();
    }
    private void UpdateCheck(LaunchCheckItem item)
    {
        for (var i = 0; i < checks.Count; i++) if (checks[i].Id == item.Id) { checks[i] = item; break; }
        UpdateCount();
    }
    private void UpdateCount()
    {
        var count = checks.Count(x => x.Status == LaunchCheckState.Passed);
        CheckCount.Text = count + " / " + checks.Count; Progress.Maximum=checks.Count; Progress.Value = count;
        UpdateTransportProgress();
    }
    private void UpdateTransportProgress()
    {
        TransportProgressText.Text=state switch
        {
            ViewState.Running when session.Active && elapsed.IsRunning=>"Сессия "+elapsed.Elapsed.ToString(elapsed.Elapsed.TotalHours>=1?@"h\:mm\:ss":@"m\:ss"),
            ViewState.Running=>"Сессия активна",ViewState.Starting=>"Запуск",ViewState.Stopping=>"Остановка",ViewState.StopFailed=>"Ожидание",
            ViewState.Stopped=>"Завершено",ViewState.ExitError=>"Ошибка",_=>checks.Count(x=>x.Status==LaunchCheckState.Passed)+" / "+checks.Count
        };
    }
    private void SetState(ViewState next, string? detail = null)
    {
        state = next;
        var status = next switch
        {
            ViewState.Checking => "Проверка файлов, хешей и настроек…", ViewState.Blocked => "Запуск заблокирован",
            ViewState.Ready => "Готов к запуску", ViewState.Starting => "Запуск сессии…",
            ViewState.Running => "Сессия активна", ViewState.Stopping => "Остановка и возврат прав на папки…",
            ViewState.Stopped => "Сессия завершена · очистка выполнена", ViewState.ExitError => "Загрузчик завершился с ошибкой",
            ViewState.StopFailed => "Не удалось подтвердить завершение", _ => "Готов к проверке"
        };
        FooterStatus.Text = status;
        FooterDetail.Text = renderOnly ? "Визуальная фикстура · игра не запускалась" : detail ?? next switch
        {
            ViewState.Ready => "Игровой прогон ещё не выполнялся", ViewState.Running => "Статус полёта не подтверждён",
            ViewState.Stopping or ViewState.StopFailed => "Лаунчер не убивает владельца принудительно",
            ViewState.Blocked => "Исправьте отмеченную проверку", _ => editor?.Remote==true ? "Соло на своём сервере" : "Локальная офлайн-сессия"
        };
        Banner.Text = detail ?? next switch
        {
            ViewState.Ready => "Проверка пройдена. Игровой прогон ещё не выполнялся.",
            ViewState.Blocked => "Есть ошибка. Игра не запускалась; последующие проверки пропущены.",
            ViewState.Running => "Сессия принадлежит этому лаунчеру. Настройки заблокированы.",
            ViewState.StopFailed => "Окно остаётся открытым. Повторная остановка ждёт штатную очистку.",
            _ => "Профиль, сборка и наборы данных проверяются до запуска."
        };
        var busy = operation is not null || session.Active || next is ViewState.Starting or ViewState.Running or ViewState.Stopping or ViewState.StopFailed;
        SettingsPanel.IsEnabled = ProfileList.IsEnabled = NewButton.IsEnabled = RegisterButton.IsEnabled = SaveButton.IsEnabled = !busy;
        PlayButton.Content = next == ViewState.StopFailed ? "Повторить остановку" : busy && next != ViewState.Checking ? "■  Остановить" : "▶  Играть";
        PlayButton.IsEnabled = session.Active || next is ViewState.Ready or ViewState.Stopped or ViewState.StopFailed || renderOnly && next == ViewState.Running;
        if (next == ViewState.Stopping) PlayButton.IsEnabled = false;
        CheckButton.IsEnabled = !busy;
        CancelButton.Visibility = operation is not null && !session.Active ? Visibility.Visible : Visibility.Collapsed;
        TransportButton.Content = busy && next != ViewState.Checking ? "■" : "▶";
        TransportButton.IsEnabled = PlayButton.IsEnabled;
        Progress.IsIndeterminate = SystemParameters.ClientAreaAnimation && next is ViewState.Checking or ViewState.Starting or ViewState.Stopping;
        StatusDot.Fill = (Brush)FindResource(next switch
        {
            ViewState.Ready or ViewState.Running or ViewState.Stopped => "SuccessBrush", ViewState.Blocked or ViewState.ExitError or ViewState.StopFailed => "DangerBrush",
            ViewState.Stopping => "WarningBrush", ViewState.Checking or ViewState.Starting => "AccentBrush", _ => "TertiaryBrush"
        });
        SessionSummary.Text = editor?.Name + "\n" + status + (editor?.Remote==true
            ? "\nСохранения и мир обслуживаются сервером." : "\nУправление игрой не включено. Телеметрия — только наблюдение.");
        UpdateTransportProgress();
    }
    private async void CheckClicked(object sender, RoutedEventArgs e) { operationTask = RunCheckAsync(false); await operationTask; }
    private async void PlayClicked(object sender, RoutedEventArgs e)
    {
        if (renderOnly) return;
        if (session.Active || state == ViewState.StopFailed) { await StopOwnedAsync(); return; }
        operationTask = RunCheckAsync(true); await operationTask;
    }
    private void TransportClicked(object sender, RoutedEventArgs e) => PlayClicked(sender,e);
    private async Task RunCheckAsync(bool launch)
    {
        if (renderOnly || editor is null || operation is not null || session.Active) return;
        operation = new(); var token = operation.Token; var id = ++generation;
        ResetChecks(); SetState(ViewState.Checking);
        try
        {
            var profile = CurrentProfile();
            var result = await LauncherSession.CheckForLaunchAsync(profile, token,
                new Progress<LaunchCheckItem>(item => { if (generation == id) UpdateCheck(item); }));
            generation++; checks.Clear(); foreach (var item in result.Checks) checks.Add(item); UpdateCount(); lastCheck = result; RefreshEditor();
            if (!result.Ready)
            {
                SetState(ViewState.Blocked); foreach (var error in result.Errors) Append(error);
                if (result.Checks.Any(c => c.Id == LaunchCheckItem.PilotSave && c.Status == LaunchCheckState.Failed)) { Advanced.IsExpanded = true; PilotSaveFolderBox.Focus(); }
                return;
            }
            if (!launch) { SetState(ViewState.Ready); return; }
            SaveProfiles(); SetTab(true); SetState(ViewState.Starting);
            var password=profile.RemoteSolo is null ? null : ServerPassword.Password;
            ServerPassword.Clear();
            await session.StartAsync(profile,password,token);
            elapsed.Restart(); timer.Start();
            if (session.Active) SetState(ViewState.Running);
        }
        catch (OperationCanceledException) { SetState(ViewState.Idle,"Проверка отменена"); }
        catch (Exception error) { Append(error.Message); SetState(ViewState.Blocked,error.Message); }
        finally { operation.Dispose(); operation = null; SetState(state); }
    }
    private async Task StopOwnedAsync()
    {
        if (renderOnly) return;
        if (!session.Active && session.LastExitCode is null) { SetState(ViewState.Idle,"Проверка отменена; сессия не запускалась"); return; }
        SetTab(true); SetState(ViewState.Stopping);
        try
        {
            var wait = session.StopAsync();
            if (await Task.WhenAny(wait,Task.Delay(TimeSpan.FromSeconds(15))) != wait) { SetState(ViewState.StopFailed); return; }
            await wait; elapsed.Stop(); SetState(ViewState.Stopped);
        }
        catch (Exception error) { Append(error.Message); SetState(ViewState.StopFailed); }
    }
    private async void CancelClicked(object sender,RoutedEventArgs e) { operation?.Cancel(); if (session.Active) await StopOwnedAsync(); }
    private void NewProfile(object sender,RoutedEventArgs e)
    {
        if (renderOnly || operation is not null || session.Active) return;
        profiles.Add(new(new() { Name="Новый профиль",BuildDirectory=AppContext.BaseDirectory })); ProfileList.SelectedIndex=profiles.Count-1; Advanced.IsExpanded=true;
    }
    // MP-10: register a commander on a friend's server, then save and select its remote profile (address, pin, email; never the password).
    private void RegisterClicked(object sender,RoutedEventArgs e)
    {
        if (renderOnly || operation is not null || session.Active) return;
        var template = editor?.Value; var remote = template?.RemoteSolo;
        var dialog = new RegisterWindow(remote?.Address ?? "", remote?.CertificateSha256 ?? "") { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Result is not { } result) return;
        try
        {
            var (list, index) = RemoteRegistration.AddProfile(profiles.Select(p => p.Value).ToArray(), template, dialog.Address, dialog.Pin, result, AppContext.BaseDirectory);
            if (index < profiles.Count) profiles[index] = new(list[index]); else profiles.Add(new(list[index]));
            ProfileList.SelectedIndex = index;
            SaveProfiles();
            var note = "Командир " + result.CommanderName + " зарегистрирован, профиль «" + list[index].Name + "» сохранён без пароля. Нажмите «Проверить», затем «Играть» и введите пароль.";
            Append(note); SetState(ViewState.Idle, note);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            var note = "Командир " + result.CommanderName + " зарегистрирован, но профиль не сохранён: " + error.Message + " Добавьте сервер вручную: адрес, отпечаток и почта " + result.Email + ".";
            Append(note); SetState(ViewState.Idle, note);
        }
    }
    private void SaveProfiles() => ProfileStore.Save(profilePath,profiles.Select(p=>p.Value).ToArray());
    private void SaveClicked(object sender,RoutedEventArgs e)
    {
        if (renderOnly) return;
        try { SaveProfiles(); Append("Профиль сохранён."); } catch(Exception error) { Append(error.Message); }
    }
    private void PolicyClicked(object sender,RoutedEventArgs e)
    {
        if(editor is not null && !renderOnly) { editor.EngineerAccess=((Control)sender).Tag.ToString()!; RefreshEditor(); }
    }
    private void StepClicked(object sender,RoutedEventArgs e)
    {
        if(editor is null || renderOnly)return;
        var parts=((Control)sender).Tag.ToString()!.Split(':');var delta=int.Parse(parts[1],System.Globalization.CultureInfo.InvariantCulture);
        if(parts[0]=="rank")editor.EngineerRank=Math.Clamp(editor.EngineerRank+delta,1,5);
        else editor.EngineerInviteQuantity=Math.Clamp(editor.EngineerInviteQuantity+delta,1,100);
    }
    private void PolicyKeyDown(object sender,KeyEventArgs e)
    {
        if(editor is null || renderOnly || e.Key is not (Key.Left or Key.Right))return;
        string[] modes=["open","simplified","missions","progression","faithful","easy"];
        var index=Array.IndexOf(modes,editor.EngineerAccess);index=Math.Clamp(index+(e.Key==Key.Left?-1:1),0,modes.Length-1);
        editor.EngineerAccess=modes[index];new[]{OpenMode,SimpleMode,MissionsMode,ProgressionMode,FaithfulMode,EasyMode}[index].Focus();RefreshEditor();e.Handled=true;
    }
    private void StepperKeyDown(object sender,KeyEventArgs e)
    {
        if(editor is null || renderOnly || e.Key is not (Key.Up or Key.Down))return;
        var delta=e.Key==Key.Up?1:-1;
        if(((FrameworkElement)sender).Tag.ToString()=="rank")editor.EngineerRank=Math.Clamp(editor.EngineerRank+delta,1,5);
        else editor.EngineerInviteQuantity=Math.Clamp(editor.EngineerInviteQuantity+delta,1,100);
        e.Handled=true;
    }
    private void BrowseClicked(object sender,RoutedEventArgs e)
    {
        if(editor is null || renderOnly || session.Active || operation is not null)return;
        var key=((Control)sender).Tag.ToString()!;
        var directory=key is "Workspace" or "BuildDirectory" or "EconomyPack" or "PinnedStarsystems";
        string? selected=null;
        if(directory) { var dialog=new OpenFolderDialog {Title="Выберите папку"};if(dialog.ShowDialog(this)==true)selected=dialog.FolderName; }
        else { var dialog=new OpenFileDialog {Title="Выберите файл",CheckFileExists=true};if(dialog.ShowDialog(this)==true)selected=dialog.FileName; }
        if(selected is not null)typeof(ProfileEditor).GetProperty(key)!.SetValue(editor,selected);
    }
    private void OpenAdvanced(object sender,RoutedEventArgs e) { Advanced.IsExpanded=!Advanced.IsExpanded; if(Advanced.IsExpanded)Advanced.BringIntoView(); }
    private void TabClicked(object sender,RoutedEventArgs e) => SetTab(((Control)sender).Tag.ToString()=="session");
    private void ShowLog(object sender,RoutedEventArgs e) => SetTab(true);
    private void SetTab(bool log) { ChecksTab.IsChecked=!log;SessionTab.IsChecked=log;ChecksView.Visibility=log?Visibility.Collapsed:Visibility.Visible;SessionView.Visibility=log?Visibility.Visible:Visibility.Collapsed; }
    private void ShowFolder(object sender,RoutedEventArgs e)
    {
        if(renderOnly || editor is null || !Directory.Exists(editor.Workspace))return;
        Process.Start(new ProcessStartInfo("explorer.exe") {UseShellExecute=true,ArgumentList={editor.Workspace}});
    }
    private void Append(string line)
    {
        if(LogBox.Text.Length>48000)LogBox.Text=LogBox.Text[^32000..];
        LogBox.AppendText(line+Environment.NewLine);LogBox.ScrollToEnd();
    }
    private async void WindowClosing(object? sender,CancelEventArgs e)
    {
        if(renderOnly || allowClose || !session.Active && operation is null)return;
        e.Cancel=true;if(closingRequested)return;closingRequested=true;ClosingSheet.Visibility=Visibility.Visible;operation?.Cancel();
        try { await operationTask; await StopOwnedAsync(); }
        catch(Exception error) { Append(error.Message); }
        if(closingRequested && !session.Active && state is not (ViewState.StopFailed or ViewState.ExitError)) { allowClose=true;Close(); }
        else if(state is ViewState.StopFailed or ViewState.ExitError) { ClosingSheet.Visibility=Visibility.Collapsed;closingRequested=false; }
    }
    private void KeepOpenClicked(object sender,RoutedEventArgs e) { closingRequested=false;ClosingSheet.Visibility=Visibility.Collapsed; }

    internal void PreparePreview(string requested)
    {
        if(!renderOnly)throw new InvalidOperationException("Visual fixtures cannot run in an interactive session.");
        profiles.Clear();profiles.Add(new(new(){Name="Offline Pilot",Account="offline-pilot",BuildDirectory=@"D:\EDO\builds\0a1b2c3",Workspace=@"D:\EDO\workspace",GameExecutable=@"D:\Games\EliteDangerous64.exe",
            EconomyPack=@"D:\EDO\workspace\data\economy",ReferencePrices=@"D:\EDO\workspace\data\prices.json",EngineeringRecipes=@"D:\EDO\workspace\data\recipes.json",PinnedStarsystems=@"D:\EDO\workspace\data\systems"}));
        profiles.Add(new(new(){Name="Прогрессия",EngineerAccess="progression"}));ProfileList.SelectedIndex=0;
        var next=requested switch {"ready"=>ViewState.Ready,"blocked"=>ViewState.Blocked,"checking"=>ViewState.Checking,"running"=>ViewState.Running,"stopping"=>ViewState.Stopping,"stopfailed"=>ViewState.StopFailed,"stopped"=>ViewState.Stopped,_=>ViewState.Idle};
        checks.Clear();foreach(var c in LaunchCheckItem.Pending())checks.Add(c with{Status=next==ViewState.Idle?LaunchCheckState.Pending:LaunchCheckState.Passed,Detail=next==ViewState.Idle?"Не проверено":"Проверено · визуальная фикстура"});
        if(next==ViewState.Blocked)
        {
            checks[5]=checks[5] with{Status=LaunchCheckState.Failed,Detail="Хеш модуля отличается от закреплённой сборки"};
            for(var i=6;i<checks.Count;i++)checks[i]=checks[i] with{Status=LaunchCheckState.Skipped,Detail="Пропущено"};
        }
        if(next==ViewState.Checking)
        {
            checks[5]=checks[5] with{Status=LaunchCheckState.Checking,Detail="Проверка…"};
            for(var i=6;i<checks.Count;i++)checks[i]=checks[i] with{Status=LaunchCheckState.Pending,Detail="Ожидание"};
        }
        HeaderMeta.Text="offline-pilot  ·  Сборка 0a1b2c3  ·  4 набора данных  ·  Открытый доступ";
        UpdateCount();SetState(next);if(next is ViewState.Running or ViewState.Stopping or ViewState.StopFailed)SetTab(true);
        RefreshEditor();
        HeaderMeta.Text="offline-pilot  ·  Сборка 0a1b2c3  ·  4 набора данных  ·  Открытый доступ";
        if(requested=="settings")Advanced.IsExpanded=true;
        if(requested=="remote")
        {
            editor!.Remote=true;editor.Address="https://solo.example.invalid/game/";
            editor.Pin=new string('a',64);editor.Email="pilot@example.invalid";
            Advanced.IsExpanded=true;ResetChecks();RefreshEditor();SetState(ViewState.Idle);
        }
        if(requested=="closing"){SetState(ViewState.Stopping);ClosingSheet.Visibility=Visibility.Visible;}
    }

    internal async Task<object> RunInteractionCheckAsync()
    {
        // Isolated empty profiles + deliberately absent data: this path cannot reach game start.
        if(renderOnly || File.Exists(profilePath))throw new InvalidOperationException("A fresh isolated profile path is required.");
        NewButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if(editor is null)throw new InvalidOperationException("Profile selection failed.");
        editor.Name="UI verification";editor.Account="synthetic-account";
        OpenMode.IsChecked=false;OpenMode.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if(OpenMode.IsChecked!=true)throw new InvalidOperationException("A selected segment became unselected.");
        if(InviteQuantityPanel.Visibility!=Visibility.Collapsed)throw new InvalidOperationException("Mission quantity shown outside missions mode.");
        editor.EngineerAccess="simplified";
        if(InviteQuantityPanel.Visibility!=Visibility.Collapsed)throw new InvalidOperationException("Mission quantity shown in simplified mode.");
        editor.EngineerAccess="missions";
        if(InviteQuantityPanel.Visibility!=Visibility.Visible||MissionsMode.IsChecked!=true)throw new InvalidOperationException("Missions invite quantity is missing.");
        editor.EngineerAccess="simplified";editor.EngineerRank=4;
        TelemetryToggle.IsChecked=true;GameLanguageBox.SelectedValue="ru";
        if(SimpleMode.IsChecked!=true || !editor.Telemetry || editor.GameLanguage!="ru")throw new InvalidOperationException("Settings binding failed.");
        SaveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var saved=ProfileStore.Load(profilePath).Last();
        if(saved.EngineerAccess!="simplified" || saved.EngineerRank!=4 || !saved.Telemetry || saved.GameLanguage!="ru")throw new InvalidOperationException("Profile persistence failed.");
        CheckButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await operationTask;
        if(state!=ViewState.Blocked || PlayButton.IsEnabled || session.Active || checks.Count!=11
            || checks.Single(x=>x.Id=="paths").Status!=LaunchCheckState.Failed)throw new InvalidOperationException("Invalid profile was not blocked.");
        editor.Name="Changed after check";
        if(state!=ViewState.Idle || PlayButton.IsEnabled || checks.Any(x=>x.Status!=LaunchCheckState.Pending))throw new InvalidOperationException("Edited profile retained stale readiness.");
        editor.Remote=true;
        editor.Address="https://localhost:8443/game/";
        editor.Pin=new string('a',64);editor.Email="synthetic@example.invalid";
        ServerPassword.Password="synthetic-private-ui-password";
        if(RemoteFields.Visibility!=Visibility.Visible || LocalRules.Visibility!=Visibility.Collapsed || LocalIdentity.Visibility!=Visibility.Collapsed)
            throw new InvalidOperationException("Remote settings visibility failed.");
        SaveProfiles();
        if(File.ReadAllText(profilePath).Contains(ServerPassword.Password,StringComparison.Ordinal))
            throw new InvalidOperationException("Password entered saved profiles.");
        var stored=ProfileStore.Load(profilePath).Last();
        if(stored.RemoteSolo?.Email!=editor.Email)throw new InvalidOperationException("Remote profile persistence failed.");
        editor.Remote=false;
        if(ServerPassword.Password.Length!=0 || LocalRules.Visibility!=Visibility.Visible)
            throw new InvalidOperationException("Mode change did not clear transient password.");
        return new { remoteProfilePersistence=true,passwordNotSaved=true,modePasswordCleared=true,remoteControls=true,profileSelection=true,segmentedSelection=true,settingsBinding=true,persistence=true,invalidPathsBlockPlay=true,
            structuredChecks=checks.Count,editedSettingsInvalidateReadiness=true,missionQuantityConditional=true,
            transportShowsChecks=TransportProgressText.Text=="0 / 11",gameStarted=false };
    }
}
