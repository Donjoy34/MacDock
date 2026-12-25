using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Microsoft.Win32;

[assembly: AssemblyTitle("MacDock")]
[assembly: AssemblyProduct("MacDock")]
[assembly: AssemblyVersion("1.0.0.0")]

// ---- the user's choices, kept in settings.txt next to the program ----
static class Set
{
    public static string Dir = AppDomain.CurrentDomain.BaseDirectory;
    public static double Size = 32, Zoom = 1.75, Dark = 50;
    public static bool AutoHide, Status = true, Corner = true, Light, Startup = true;
    static string FilePath { get { return Path.Combine(Dir, "settings.txt"); } }

    public static void Load()
    {
        string[] lines;
        try { lines = File.ReadAllLines(FilePath); } catch (IOException) { return; } // none yet: the defaults
        foreach (string[] p in lines.Select(l => l.Split('=')).Where(p => p.Length == 2))
        {
            double n; if (!double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out n) || double.IsNaN(n)) continue;
            switch (p[0])
            {
                case "size": Size = Math.Round(Clamp(n, 24, 56)); break;
                case "zoom": Zoom = Clamp(n, 1, 2.2); break;
                case "dark": Dark = Clamp(n, 0, 100); break;
                case "autohide": AutoHide = n != 0; break;
                case "status": Status = n != 0; break;
                case "corner": Corner = n != 0; break;
                case "light": Light = n != 0; break;
                case "startup": Startup = n != 0; break;
            }
        }
    }
    static double Clamp(double v, double low, double high) { return Math.Max(low, Math.Min(high, v)); }

    public static void Save()
    {
        Store(FilePath, new[] { "size=" + Text(Size), "zoom=" + Text(Zoom), "dark=" + Text(Dark), "autohide=" + Text(AutoHide), "status=" + Text(Status),
            "corner=" + Text(Corner), "light=" + Text(Light), "startup=" + Text(Startup) });
    }
    static string Text(object v) { return Convert.ToDouble(v).ToString(CultureInfo.InvariantCulture); }

    // Written beside the old file first, so a full disk can never leave a half-written one.
    public static void Store(string path, string[] lines)
    {
        try { File.WriteAllLines(path + ".new", lines); File.Copy(path + ".new", path, true); File.Delete(path + ".new"); }
        catch (Exception ex)
        {
            if (!(ex is IOException || ex is UnauthorizedAccessException)) throw;
            MessageBox.Show("This change will be forgotten when the dock restarts:\n" + ex.Message, "MacDock");
        }
    }
}

// ---- installing, removing, and going back to the normal taskbar ----
static class Setup
{
    public static readonly string Home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "MacDock");
    static readonly string Exe = Path.Combine(Home, "MacDock.exe"), Programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs),
        StartupLink = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "MacDock.lnk"),
        MenuLink = Path.Combine(Programs, "MacDock.lnk"), BackLink = Path.Combine(Programs, "Back to Windows Taskbar.lnk");
    const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\MacDock";
    public static bool Installed { get { return string.Equals(Set.Dir.TrimEnd('\\'), Home, StringComparison.OrdinalIgnoreCase); } }

    static void Link(string path, string arguments)
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
        dynamic link = shell.CreateShortcut(path);
        link.TargetPath = Exe; link.Arguments = arguments; link.WorkingDirectory = Home;
        link.Save();
    }

    // Makes "start with Windows" match the setting; writes nothing when it already does.
    public static void SyncStartup(bool on)
    {
        if (!Installed && on) return;
        if (on && !File.Exists(StartupLink)) Link(StartupLink, ""); else if (!on) File.Delete(StartupLink);
    }

    static bool CloseDock()
    {
        IntPtr h = Native.RunningDock();
        if (h != IntPtr.Zero) Native.PostMessage(h, 0x10, IntPtr.Zero, IntPtr.Zero);
        using (var m = new Mutex(false, Dock.OnlyOne))
        {
            try { if (!m.WaitOne(8000)) return false; } catch (AbandonedMutexException) { }
            m.ReleaseMutex();
        }
        return true;
    }

    public static void Install(bool startup)
    {
        if (!CloseDock()) throw new IOException("The dock that is running now did not close. Please quit it and try again.");
        Directory.CreateDirectory(Home);
        byte[] me = File.ReadAllBytes(Assembly.GetExecutingAssembly().Location);
        for (int tries = 0; ; tries++) // the old one can stay locked for a moment after closing
            try { File.WriteAllBytes(Exe + ".new", me); File.Copy(Exe + ".new", Exe, true); File.Delete(Exe + ".new"); break; }
            catch (IOException) { if (tries > 10) throw; Thread.Sleep(200); }
        Set.Dir = Home; Set.Load(); Set.Startup = startup; Set.Save();
        File.Delete(StartupLink); SyncStartup(startup);
        Link(MenuLink, ""); Link(BackLink, "--restore");
        using (RegistryKey k = Registry.CurrentUser.CreateSubKey(UninstallKey))
        {
            k.SetValue("DisplayName", "MacDock"); k.SetValue("DisplayVersion", "1.0"); k.SetValue("DisplayIcon", Exe); k.SetValue("InstallLocation", Home);
            k.SetValue("UninstallString", "\"" + Exe + "\" --uninstall"); k.SetValue("QuietUninstallString", "\"" + Exe + "\" --uninstall --quiet");
            k.SetValue("NoModify", 1); k.SetValue("NoRepair", 1); k.SetValue("EstimatedSize", me.Length / 1024);
        }
        Process.Start(Exe).Dispose();
    }

    public static int Uninstall(bool quiet)
    {
        if (!quiet && MessageBox.Show("Remove MacDock and go back to the normal Windows taskbar?", "MacDock", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return 1;
        BackToWindows();
        File.Delete(MenuLink); File.Delete(BackLink);
        Registry.CurrentUser.DeleteSubKey(UninstallKey, false);
        foreach (string f in new[] { "settings.txt", "removed.txt" }) File.Delete(Path.Combine(Home, f));
        // a running program cannot delete itself; only removes the folder when nothing else is in it
        Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 3 127.0.0.1 >nul & del \"" + Exe + "\" & rmdir \"" + Home + "\"")
            { CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = Path.GetTempPath() }).Dispose();
        return 0;
    }

    // Closes the dock and keeps it closed after a restart, until it is opened from the Start menu again.
    public static void BackToWindows()
    {
        CloseDock();
        File.Delete(StartupLink);
        Native.RestoreTaskbar();
    }

    public static Window InstallWindow()
    {
        bool update = File.Exists(Exe);
        Window w = Look("MacDock Setup", @"
<TextBlock Text='MacDock' FontSize='26' FontWeight='SemiBold'/>
<TextBlock Margin='0,6,0,18' TextWrapping='Wrap' Opacity='0.7' Text='A smooth, glassy dock instead of the Windows taskbar. You can go back to the normal taskbar at any time.'/>
<Border Style='{StaticResource card}'><CheckBox x:Name='startup' IsChecked='True' Content='Start with Windows'/></Border>
<Button x:Name='go' Style='{StaticResource main}' IsDefault='True' Content='" + (update ? "Update" : "Install") + @"'/>
<Button x:Name='remove' Content='Uninstall' Visibility='" + (update ? "Visible" : "Collapsed") + @"'/>");
        w.Loaded += delegate { w.Topmost = true; w.Activate(); w.Topmost = false; }; // never opens behind other windows
        ((Button)w.FindName("go")).Click += delegate
        {
            try { Install(((CheckBox)w.FindName("startup")).IsChecked == true); w.Close(); }
            catch (Exception ex) { MessageBox.Show(w, "MacDock could not be installed:\n" + ex.Message, "MacDock"); }
        };
        ((Button)w.FindName("remove")).Click += delegate { if (Uninstall(false) == 0) w.Close(); };
        return w;
    }

    static Window open;
    public static void ShowSettings(Action changed)
    {
        if (open != null) { open.Activate(); return; }
        Window w = open = Look("Dock Settings", @"
<TextBlock Text='Dock Settings' FontSize='22' FontWeight='SemiBold' Margin='0,0,0,14'/>
<Border Style='{StaticResource card}'><StackPanel>
  <TextBlock Text='Icon size'/><Slider x:Name='size' AutomationProperties.Name='Icon size' Minimum='24' Maximum='56' SmallChange='1' LargeChange='4'/>
  <TextBlock Text='Magnification'/><Slider x:Name='zoom' AutomationProperties.Name='Magnification' Minimum='1' Maximum='2.2' SmallChange='0.05' LargeChange='0.2'/>
  <TextBlock Text='Glass darkness'/><Slider x:Name='dark' AutomationProperties.Name='Glass darkness' Minimum='0' Maximum='100' SmallChange='2' LargeChange='10'/>
</StackPanel></Border>
<Border Style='{StaticResource card}'><StackPanel>
  <CheckBox x:Name='autohide' Content='Hide the dock until the mouse touches the bottom edge'/>
  <CheckBox x:Name='status' Content='Show Wi-Fi and battery'/>
  <CheckBox x:Name='corner' Content='Show desktop from the bottom right corner'/>
  <CheckBox x:Name='light' Content='Light effects, for slow laptops (no glass or blur)'/>
  <CheckBox x:Name='startup' Content='Start with Windows'/>
</StackPanel></Border>
<Button x:Name='reset' Content='Reset to defaults'/>
<Button x:Name='back' Content='Go back to the Windows taskbar'/>
<TextBlock TextWrapping='Wrap' Opacity='0.6' FontSize='11' Margin='2,6,0,0' Text='To use the dock again later, open MacDock from the Start menu.'/>");
        Func<string, Slider> slider = n => (Slider)w.FindName(n);
        Func<string, CheckBox> box = n => (CheckBox)w.FindName(n);
        bool filling = false;
        Action fill = delegate
        {
            filling = true;
            slider("size").Value = Set.Size; slider("zoom").Value = Set.Zoom; slider("dark").Value = Set.Dark;
            box("autohide").IsChecked = Set.AutoHide; box("status").IsChecked = Set.Status; box("corner").IsChecked = Set.Corner; box("light").IsChecked = Set.Light; box("startup").IsChecked = Set.Startup;
            filling = false;
        };
        // applied a moment after the last change, so dragging a slider stays smooth
        var soon = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        Action apply = delegate
        {
            soon.Stop();
            Set.Size = Math.Round(slider("size").Value); Set.Zoom = Math.Round(slider("zoom").Value, 2); Set.Dark = Math.Round(slider("dark").Value);
            Set.AutoHide = box("autohide").IsChecked == true; Set.Status = box("status").IsChecked == true; Set.Corner = box("corner").IsChecked == true;
            Set.Light = box("light").IsChecked == true; Set.Startup = box("startup").IsChecked == true;
            Set.Save(); SyncStartup(Set.Startup); changed();
        };
        soon.Tick += delegate { apply(); };
        RoutedEventHandler touched = delegate { if (!filling) { soon.Stop(); soon.Start(); } };
        fill();
        w.AddHandler(RangeBase.ValueChangedEvent, new RoutedPropertyChangedEventHandler<double>(delegate { touched(null, null); }));
        w.AddHandler(ToggleButton.CheckedEvent, touched); w.AddHandler(ToggleButton.UncheckedEvent, touched);
        ((Button)w.FindName("reset")).Click += delegate
        {
            slider("size").Value = 32; slider("zoom").Value = 1.75; slider("dark").Value = 50;
            box("autohide").IsChecked = box("light").IsChecked = false; box("status").IsChecked = box("corner").IsChecked = box("startup").IsChecked = true;
        };
        ((Button)w.FindName("back")).Click += delegate { SyncStartup(false); Application.Current.Shutdown(); };
        w.Closed += delegate { open = null; if (soon.IsEnabled) apply(); };
        w.Show(); w.Activate();
    }

    static Window Look(string title, string content)
    {
        return (Window)System.Windows.Markup.XamlReader.Parse(@"<Window xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'
 Title='" + title + @"' Width='400' SizeToContent='Height' ResizeMode='CanMinimize' WindowStartupLocation='CenterScreen' Background='#F4F4F7' Foreground='#1D1D1F' FontFamily='Segoe UI Variable Text, Segoe UI' FontSize='13'>
<Window.Resources>
<Style x:Key='card' TargetType='Border'><Setter Property='Background' Value='White'/><Setter Property='CornerRadius' Value='10'/><Setter Property='Padding' Value='14,8'/><Setter Property='Margin' Value='0,0,0,12'/></Style>
<Style TargetType='CheckBox'><Setter Property='Margin' Value='0,6'/><Setter Property='Template'><Setter.Value><ControlTemplate TargetType='CheckBox'>
  <DockPanel Background='Transparent'>
    <Border x:Name='t' DockPanel.Dock='Right' Width='38' Height='22' CornerRadius='11' Background='#D5D5DA' BorderThickness='2' BorderBrush='Transparent' VerticalAlignment='Center'><Ellipse x:Name='k' Width='16' Height='16' Margin='1,0' Fill='White' HorizontalAlignment='Left'/></Border>
    <TextBlock Text='{TemplateBinding Content}' TextWrapping='Wrap' VerticalAlignment='Center' Margin='0,0,12,0'/>
  </DockPanel>
  <ControlTemplate.Triggers>
    <Trigger Property='IsChecked' Value='True'><Setter TargetName='t' Property='Background' Value='#0A6CFF'/><Setter TargetName='k' Property='HorizontalAlignment' Value='Right'/></Trigger>
    <Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='t' Property='BorderBrush' Value='#80003C99'/></Trigger>
  </ControlTemplate.Triggers></ControlTemplate></Setter.Value></Setter></Style>
<Style TargetType='Slider'><Setter Property='Margin' Value='0,4,0,10'/><Setter Property='IsMoveToPointEnabled' Value='True'/><Setter Property='Template'><Setter.Value><ControlTemplate TargetType='Slider'>
  <Grid Height='22' Background='Transparent'><Border Height='4' CornerRadius='2' Background='#D5D5DA'/>
    <Track x:Name='PART_Track'>
      <Track.DecreaseRepeatButton><RepeatButton Command='Slider.DecreaseLarge' Focusable='False'><RepeatButton.Template><ControlTemplate TargetType='RepeatButton'><Border Background='Transparent'><Border Height='4' CornerRadius='2' Background='#0A6CFF'/></Border></ControlTemplate></RepeatButton.Template></RepeatButton></Track.DecreaseRepeatButton>
      <Track.IncreaseRepeatButton><RepeatButton Command='Slider.IncreaseLarge' Focusable='False'><RepeatButton.Template><ControlTemplate TargetType='RepeatButton'><Border Background='Transparent'/></ControlTemplate></RepeatButton.Template></RepeatButton></Track.IncreaseRepeatButton>
      <Track.Thumb><Thumb><Thumb.Template><ControlTemplate TargetType='Thumb'><Ellipse Width='20' Height='20' Fill='White' Stroke='#B8B8C0' StrokeThickness='1'/></ControlTemplate></Thumb.Template></Thumb></Track.Thumb>
    </Track></Grid></ControlTemplate></Setter.Value></Setter></Style>
<Style x:Key='plain' TargetType='Button'><Setter Property='Margin' Value='0,0,0,8'/><Setter Property='Background' Value='White'/><Setter Property='Template'><Setter.Value><ControlTemplate TargetType='Button'>
  <Border x:Name='b' CornerRadius='8' Padding='12,9' Background='{TemplateBinding Background}' BorderThickness='2' BorderBrush='Transparent'><ContentPresenter HorizontalAlignment='Center'/></Border>
  <ControlTemplate.Triggers><Trigger Property='IsMouseOver' Value='True'><Setter TargetName='b' Property='Opacity' Value='0.8'/></Trigger><Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='b' Property='BorderBrush' Value='#80003C99'/></Trigger></ControlTemplate.Triggers>
  </ControlTemplate></Setter.Value></Setter></Style>
<Style TargetType='Button' BasedOn='{StaticResource plain}'/>
<Style x:Key='main' TargetType='Button' BasedOn='{StaticResource plain}'><Setter Property='Background' Value='#0A6CFF'/><Setter Property='Foreground' Value='White'/></Style>
</Window.Resources>
<StackPanel Margin='22,18,22,14'>" + content + "</StackPanel></Window>");
    }
}
