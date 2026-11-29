using MultipleRobloxInstances.Resources;
using Newtonsoft.Json.Linq;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace MultipleRobloxInstances
{
    public partial class MainWindow : Window
    {
        public readonly string Version = "2.3";
        public readonly string RobloxPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roblox");
        public Mutex? RobloxLock;
        public FileStream? RobloxCookieLock;
        public readonly string WindowsUser = Environment.UserDomainName + "\\" + Environment.UserName;
        private static readonly HttpClient RobloxAPI = new();
        private static readonly Regex GameJoinRegex = new Regex(@"\buniverseid:(\d+).*?\buserid:(\d+)", RegexOptions.Compiled); // do not touch this...
        private readonly object LogGate = new object();
        private readonly HashSet<string> ClaimedLogs = new(StringComparer.OrdinalIgnoreCase);
        private FileSystemWatcher? LogWatch;

        public int RobloxInstancesOpen()
        {
            Process[] pname = Process.GetProcessesByName("RobloxPlayerBeta");
            try { return pname.Length; }
            finally
            {
                foreach (Process p in pname) { p.Dispose(); }
            }
        }

        public string[] ReadViaShadowCopy(string filePath)
        {
            string tempPath = Path.Combine(Path.GetTempPath(), "MRI_" + Guid.NewGuid().ToString("N") + ".log");

            try
            {
                // keep trying...
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        File.Copy(filePath, tempPath, overwrite: true);
                        break;
                    }
                    catch (IOException) when (attempt < 4)
                    {
                        Thread.Sleep(100);
                    }
                }

                return File.ReadAllLines(tempPath);
            }
            finally
            {
                try { File.Delete(tempPath); }
                catch (IOException) { }
            }
        }


        public Dictionary<string, string>? GetRobloxDetails(string[] Lines)
        {
            foreach (string line in Lines)
            {
                if (line.Contains("game_join_loadtime"))
                {
                    // Use a regex to extract universeid and userid
                    Match match = GameJoinRegex.Match(line);
                    if (match.Success)
                    {
                        string universeId = match.Groups[1].Value;
                        string userId = match.Groups[2].Value;         
                        Dictionary<string, string> Data = new()
                        {
                            { "Universe", universeId },
                            { "UserID", userId }
                        };
                        return Data;
                    }
                }       
            }
            return null;
        }

        // UI animations taken from MainDab
        public void Fade(DependencyObject ElementName, double Start, double End, double Time)
        {
            DoubleAnimation Anims = new DoubleAnimation()
            {
                From = Start,
                To = End,
                Duration = TimeSpan.FromSeconds(Time),
                EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseInOut }
            };
            Storyboard.SetTarget(Anims, ElementName);
            Storyboard.SetTargetProperty(Anims, new PropertyPath(OpacityProperty));
            Storyboard storyboard = new Storyboard();
            storyboard.Children.Add(Anims);
            storyboard.Begin();
        }

        public void Move(DependencyObject ElementName, Thickness Origin, Thickness Location, double Time)
        {
            ThicknessAnimation Anims = new ThicknessAnimation()
            {
                From = Origin,
                To = Location,
                Duration = TimeSpan.FromSeconds(Time),
                EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseInOut }
            };
            Storyboard.SetTarget(Anims, ElementName);
            Storyboard.SetTargetProperty(Anims, new PropertyPath(MarginProperty));
            Storyboard storyboard = new Storyboard();
            storyboard.Children.Add(Anims);
            storyboard.Begin();
        }

        // ---------------- //
        // ** MAIN LOGIC ** //
        // ---------------- //

        /*
         Roblox writes one log per client launch, so the logs folder is the launch signal. Watching it avoids
         Win32_ProcessStartTrace, which was the only thing that required administrator rights.
        */
        private void StartLogWatch()
        {
            DirectoryInfo Logs = new DirectoryInfo(Path.Combine(RobloxPath, "logs"));
            if (!Logs.Exists)
            {
                return;
            }

            LogWatch = new FileSystemWatcher(Logs.FullName, "*_last.log")
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.CreationTime,
                IncludeSubdirectories = false
            };
            LogWatch.Created += LogWatchCreated;
            LogWatch.Error += (_, _) =>
            {
                try { LogWatch?.Dispose(); }
                catch { }
                StartLogWatch();
            };
            LogWatch.EnableRaisingEvents = true;
        }

        // Logs that already exist belong to clients that are gone (or were just closed), so don't card them.
        private void ClaimExistingLogs()
        {
            DirectoryInfo Logs = new DirectoryInfo(Path.Combine(RobloxPath, "logs"));
            if (!Logs.Exists)
            {
                return;
            }

            lock (LogGate)
            {
                foreach (FileInfo Log in Logs.GetFiles("*_last.log"))
                {
                    ClaimedLogs.Add(Log.FullName);
                }
            }
        }

        private void LogWatchCreated(object sender, FileSystemEventArgs e)
        {
            string Name = Path.GetFileName(e.FullPath);

            // every launch also creates a CrashHandler log, which never contains game details
            if (!Name.Contains("_Player_") || Name.Contains("_CrashHandler_"))
            {
                return;
            }

            _ = Task.Run(() => HandleNewLog(e.FullPath));
        }

        private async Task HandleNewLog(string File)
        {
            // the file exists before Roblox writes anything to it
            await Task.Delay(500);

            lock (LogGate)
            {
                if (!ClaimedLogs.Add(File))
                {
                    return;
                }
            }

            await ReadFromLog(File);
        }

        // Roblox holds its log open for the whole session, so a file we can open exclusively means the client is gone.
        private static bool IsLogReleased(string File)
        {
            if (!System.IO.File.Exists(File))
            {
                return true;
            }

            try
            {
                using FileStream Stream = new FileStream(File, FileMode.Open, FileAccess.Read, FileShare.None);
                return true;
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }

        // reports which process holds a file, which is how we find the client to kill
        private static int? ProcessHoldingFile(string File)
        {
            uint Session;
            if (RmStartSession(out Session, 0, Guid.NewGuid().ToString("N")) != 0) { return null; }

            try
            {
                string[] Files = { File };
                if (RmRegisterResources(Session, 1, Files, 0, null, 0, null) != 0)  { return null; }

                uint Needed = 0;
                uint Count = 0;
                uint Reasons = 0;
                if (RmGetList(Session, out Needed, ref Count, null, ref Reasons) != 234 || Needed == 0) { return null; }

                RM_PROCESS_INFO[] Infos = new RM_PROCESS_INFO[Needed];
                Count = Needed;
                if (RmGetList(Session, out Needed, ref Count, Infos, ref Reasons) != 0) { return null;  }

                for (int i = 0; i < Count; i++)
                {
                    int ProcessID = Infos[i].Process.dwProcessId;
                    try
                    {
                        using Process Candidate = Process.GetProcessById(ProcessID);
                        if (Candidate.ProcessName == "RobloxPlayerBeta") { return ProcessID; }
                    }
                    catch (Exception) { }
                }

                return null;
            }
            finally { RmEndSession(Session); }
        }

        public async Task ReadFromLog(string File)
        {
            string GameName = "Failed to obtain";
            string DisplayName = "Failed to obtain";
            string RobloxUsername = "Failed to obtain";
            string RobloxAvatarUrl = "Failed";
            bool ObtainedRobloxDetails = false;

            RobloxInstance? Card = null;

            void RemoveCard()
            {
                RobloxInstance? Instance = Card;
                if (Instance == null) { return; }

                Card = null;
                this.Dispatcher.Invoke(() =>
                {
                    this.WP1.Children.Remove(Instance);
                    UpdateEmptyState();
                });
            }

            try
            {
                int ReleasedChecks = 0;
                while (true)
                {
                    if (!ObtainedRobloxDetails)
                    {
                        try
                        {
                            string[] Data = ReadViaShadowCopy(File);
                            Dictionary<string, string>? RobloxDetails = GetRobloxDetails(Data);

                            if (RobloxDetails != null)
                            {
                                string UniverseID = RobloxDetails["Universe"];
                                string RobloxID = RobloxDetails["UserID"];

                                // universe -> place name
                                try
                                {
                                    using HttpResponseMessage UniverseRes = await RobloxAPI.GetAsync($"https://games.roblox.com/v1/games?universeIds={UniverseID}");
                                    string UniverseResString = await UniverseRes.Content.ReadAsStringAsync();

                                    // damn roblox
                                    if (String.IsNullOrEmpty(UniverseResString) || UniverseResString == "{\"data\":[]}")
                                    {
                                        GameName = "[Private experience]";
                                    }
                                    else
                                    {
                                        JObject UniverseJson = JObject.Parse(UniverseResString);
                                        GameName = UniverseJson["data"][0]["name"].ToString();
                                    }
                                }
                                catch (Exception) { }

                                // user id -> username
                                try
                                {
                                    using HttpResponseMessage UsernameRes = await RobloxAPI.GetAsync($"https://users.roblox.com/v1/users/{RobloxID}");
                                    string UsernameResString = await UsernameRes.Content.ReadAsStringAsync();
                                    JObject UsernameJson = JObject.Parse(UsernameResString);
                                    DisplayName = UsernameJson["displayName"].ToString();
                                    RobloxUsername = UsernameJson["name"].ToString();
                                }
                                catch (Exception) { }

                                // user id -> avatar img
                                try
                                {
                                    using HttpResponseMessage AvatarRes = await RobloxAPI.GetAsync($"https://thumbnails.roblox.com/v1/users/avatar-headshot?size=150x150&format=png&userIds={RobloxID}");
                                    string AvatarResString = await AvatarRes.Content.ReadAsStringAsync();
                                    JObject AvatarJson = JObject.Parse(AvatarResString);
                                    RobloxAvatarUrl = AvatarJson["data"][0]["imageUrl"].ToString();
                                }
                                catch (Exception) { }

                                BitmapImage? AvatarImage = null;
                                try
                                {
                                    if (!String.IsNullOrEmpty(RobloxAvatarUrl) && RobloxAvatarUrl != "Failed")
                                    {
                                        byte[] AvatarBytes = await RobloxAPI.GetByteArrayAsync(RobloxAvatarUrl);
                                        BitmapImage Bitmap = new BitmapImage();
                                        using (MemoryStream Stream = new MemoryStream(AvatarBytes))
                                        {
                                            Bitmap.BeginInit();
                                            Bitmap.CacheOption = BitmapCacheOption.OnLoad;
                                            Bitmap.StreamSource = Stream;
                                            Bitmap.EndInit();
                                        }
                                        Bitmap.Freeze();
                                        AvatarImage = Bitmap;
                                    }
                                }
                                catch (Exception) { }

                                await this.Dispatcher.InvokeAsync(() =>
                                {
                                    // add to UI
                                    RobloxInstance NewInstance = new RobloxInstance();
                                    Card = NewInstance;
                                    this.WP1.Children.Add(NewInstance);
                                    UpdateEmptyState();

                                    // button
                                    void KillRoblox()
                                    {
                                        try
                                        {
                                            if (ProcessHoldingFile(File) is int ProcessID)
                                            {
                                                using Process Target = Process.GetProcessById(ProcessID);
                                                Target.Kill();
                                            }
                                        }
                                        catch (Exception) { RemoveCard(); }
                                    }

                                    NewInstance.KilInstance.Click += (_, _) => KillRoblox();

                                    NewInstance.DisplayName.Content = DisplayName;
                                    NewInstance.FullUsername.Content = RobloxUsername;
                                    NewInstance.GameName.Content = GameName;

                                    if (AvatarImage != null)
                                    {
                                        NewInstance.PFP.Source = AvatarImage;
                                    }

                                    _ = AnimateCardIn(NewInstance);
                                });

                                ObtainedRobloxDetails = true;
                            }
                        }
                        catch (Exception) { }
                    }

                    if (IsLogReleased(File))
                    {
                        if (++ReleasedChecks >= 3) { break; }
                    }
                    else { ReleasedChecks = 0; }

                    await Task.Delay(1000);
                }
            }
            catch (Exception) { }
            finally
            {
                try { RemoveCard(); }
                catch { }
            }
        }

        private void UpdateEmptyState()
        {
            EmptyState.Visibility = WP1.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private async Task AnimateCardIn(RobloxInstance NewInstance)
        {
            try
            {
                Fade(NewInstance.PFP, 1, 0, 0);
                Fade(NewInstance.DisplayName, 1, 0, 0);
                Fade(NewInstance.FullUsername, 1, 0, 0);
                Fade(NewInstance.GameName, 1, 0, 0);
                Fade(NewInstance.KilInstance, 1, 0, 0);

                await Task.Delay(100);
                Fade(NewInstance.PFP, 0, 1, 0.5);
                Move(NewInstance.PFP, new Thickness(NewInstance.PFP.Margin.Left, NewInstance.PFP.Margin.Top - 20, NewInstance.PFP.Margin.Right, NewInstance.PFP.Margin.Bottom), NewInstance.PFP.Margin, 0.75);
                await Task.Delay(100);
                Fade(NewInstance.DisplayName, 0, 1, 0.5);
                Move(NewInstance.DisplayName, new Thickness(NewInstance.DisplayName.Margin.Left, NewInstance.DisplayName.Margin.Top - 20, NewInstance.DisplayName.Margin.Right, NewInstance.DisplayName.Margin.Bottom), NewInstance.DisplayName.Margin, 0.75);
                await Task.Delay(100);
                Fade(NewInstance.FullUsername, 0, 1, 0.5);
                Move(NewInstance.FullUsername, new Thickness(NewInstance.FullUsername.Margin.Left, NewInstance.FullUsername.Margin.Top - 20, NewInstance.FullUsername.Margin.Right, NewInstance.FullUsername.Margin.Bottom), NewInstance.FullUsername.Margin, 0.75);
                await Task.Delay(100);
                Fade(NewInstance.GameName, 0, 1, 0.5);
                Move(NewInstance.GameName, new Thickness(NewInstance.GameName.Margin.Left, NewInstance.GameName.Margin.Top - 20, NewInstance.GameName.Margin.Right, NewInstance.GameName.Margin.Bottom), NewInstance.GameName.Margin, 0.75);
                await Task.Delay(100);
                Fade(NewInstance.KilInstance, 0, 1, 0.5);
                Move(NewInstance.KilInstance, new Thickness(NewInstance.KilInstance.Margin.Left, NewInstance.KilInstance.Margin.Top - 20, NewInstance.KilInstance.Margin.Right, NewInstance.KilInstance.Margin.Bottom), NewInstance.KilInstance.Margin, 0.75);
            }
            catch (Exception) { }
        }

        public MainWindow()
        {
            InitializeComponent();

            // make sure Roblox is installed
            if (!Directory.Exists(RobloxPath))
            {

                MessageBox.Show("Roblox does not exist / Roblox cannot be found", "Roblox needs to be installed in C:\\Users\\[YourWindowsUsername]\\AppData\\Local\\Roblox. Multiple Roblox Instances could not find this folder. Make you are using the Roblox downloaded from Roblox (not from Microsoft Store).\n\nMultiple Roblox Instances will now close.");
                Process.Start("https://www.roblox.com/download");
                DisposeResources();
                Environment.Exit(0);
            }

            // check and see if roblox is open
            if (RobloxInstancesOpen() > 0){               
                MessageBoxResult result = MessageBox.Show("Multiple Roblox Instances needs to close Roblox.", "Roblox needs to be closed before Multiple Roblox Instances starts.\n\nShould Multiple Roblox Instances close all instances of Roblox [Yes]? If [No]. Multiple Roblox Instances will close, allowing you to close Roblox manually.\n\nWARNING: If you have any unsaved data in Roblox, click [No], save your data, and close Roblox. Make sure to open Multiple Roblox Instances before starting Roblox.", MessageBoxButton.YesNo);
                if (result == MessageBoxResult.Yes)
                {
                    try
                    {
                        foreach (Process proc in Process.GetProcessesByName("RobloxPlayerBeta"))
                        {
                            using (proc)
                            {
                                proc.Kill();
                            }
                        }
                    }
                    catch { }
                }
                else
                {
                    DisposeResources();
                    Environment.Exit(0);
                }
            }

            _ = CheckForUpdate();
            ClaimExistingLogs();
            StartLogWatch();


            try { Mutex.OpenExisting("ROBLOX_singletonMutex").Close(); }
            catch{ }

            RobloxLock = new Mutex(true, "ROBLOX_singletonMutex", out bool success);
            if (!success)
            {
                MessageBox.Show("Failed to lock Roblox process, maybe another software you're using (i.e. a Roblox launcher) already utilises multiple roblox instances?");
            }

            /*
             Voidstrap deals with error 773 using an ingenius method by making RobloxCookies.dat write-only, however we can lock the file to achieve the same result
             (so thank you Voidstrap for this idea)
             https://github.com/voidstrap/Voidstrap/blob/main/Bloxstrap/Utilities.cs
            */
            try
            {
                RobloxCookieLock = new FileStream(System.IO.Path.Combine(RobloxPath, "LocalStorage", "RobloxCookies.dat"), FileMode.Open, FileAccess.Read, FileShare.None);
            }
            catch (Exception)
            {
                MessageBox.Show($"Failed to apply Error 773 fix, maybe another program (i.e. a Roblox launcher) already applied some fix?");
            }
        }

        // ------------- //
        // ** TOP BAR ** //
        // ------------- //
        private void Window_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left || e.ButtonState != MouseButtonState.Pressed)
            {
                return;
            }
            for (DependencyObject? Node = e.OriginalSource as DependencyObject; Node != null && Node != this; Node = GetParentNode(Node))
            {
                if (Node is ButtonBase or ScrollBar or Thumb or TextBoxBase)
                {
                    return;
                }
            }
            try { DragMove(); }
            catch (InvalidOperationException) { }
        }

        private static DependencyObject? GetParentNode(DependencyObject Node)
        {
            if (Node is Visual)
            {
                return VisualTreeHelper.GetParent(Node);
            }

            return Node is FrameworkContentElement Content ? Content.Parent : null;
        }

        private async Task CheckForUpdate()
        {
            try
            {
                string VersionGet = await RobloxAPI.GetStringAsync("https://raw.githubusercontent.com/Avaluate/MultipleRobloxInstances/refs/heads/main/UpdateAssets/Version");

                // github adds an extra line for some reason
                string? OnlineVersion = VersionGet.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                if (OnlineVersion != null && OnlineVersion != Version)
                {
                    UpdateAvailable.Text = "Update Available: Version " + OnlineVersion;
                    UpdateAvailable.Visibility = Visibility.Visible;
                }
            }
            catch (Exception) { }
        }

        private void DisposeResources()
        {
            try { LogWatch?.Dispose(); }
            catch { }
            LogWatch = null;

            try { RobloxLock?.ReleaseMutex(); }
            catch { }
            try { RobloxLock?.Close(); }
            catch { }
            RobloxLock = null;

            try { RobloxCookieLock?.Dispose(); }
            catch { }
            RobloxCookieLock = null;
        }

        private void UpdateAvailable_MouseDown(object sender, MouseButtonEventArgs e)
        {
            Process.Start(new ProcessStartInfo { FileName = "https://github.com/Avaluate/MultipleRobloxInstances/releases/", UseShellExecute = true });
        }

        private void Minimise_Click(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState.Minimized;
        }

        private void Close_Click(object sender, RoutedEventArgs e)
        {
            DisposeResources();
            Environment.Exit(0);
        }

        // ---------------- //
        // ** STATUS BAR ** //
        // ---------------- //
        private void WebsiteIcon_MouseDown(object sender, MouseButtonEventArgs e)
        {
            Process.Start(new ProcessStartInfo { FileName = "https://github.com/Avaluate/MultipleRobloxInstances/wiki", UseShellExecute = true });
        }

        private void TelegramIcon_MouseDown(object sender, MouseButtonEventArgs e)
        {
            Process.Start(new ProcessStartInfo { FileName = "https://t.me/maindabnow", UseShellExecute = true });
        }

        private void DiscordIcon_MouseDown(object sender, MouseButtonEventArgs e)
        {
            Process.Start(new ProcessStartInfo { FileName = "https://maindab.org/discord", UseShellExecute = true });
        }

        private void GitHubIcon_MouseDown(object sender, MouseButtonEventArgs e)
        {
            Process.Start(new ProcessStartInfo { FileName = "https://github.com/Avaluate/MultipleRobloxInstances", UseShellExecute = true });
        }

        // Handling startup anim
        private async void RootGrid_Loaded(object sender, RoutedEventArgs e)
        {
            // make all components transparent at first
            Fade(MW, 1, 0, 0);
            Fade(WindowTitle, 1, 0, 0);
            Fade(VersionBorder, 1, 0, 0);
            Fade(VersionText, 1, 0, 0);
            Fade(Minimise, 1, 0, 0);
            Fade(CloseWindow, 1, 0, 0);
            Fade(StatusText, 1, 0, 0);
            Fade(WebsiteIcon, 1, 0, 0);
            Fade(TelegramIcon, 1, 0, 0);
            Fade(DiscordIcon, 1, 0, 0);
            Fade(GitHubIcon, 1, 0, 0);
            Fade(EmptyState, 1, 0, 0);

            UpdateEmptyState();

            await Task.Delay(100);
            Fade(MW, 0, 1, 1);
            await Task.Delay(100);
            Fade(EmptyState, 0, 1, 0.5);
            Fade(WindowTitle, 0, 1, 0.5);
            Move(WindowTitle, new Thickness(WindowTitle.Margin.Left, WindowTitle.Margin.Top - 30, WindowTitle.Margin.Right, WindowTitle.Margin.Bottom), WindowTitle.Margin, 0.75);
            await Task.Delay(100);
            Fade(VersionBorder, 0, 1, 0.5);
            Move(VersionBorder, new Thickness(VersionBorder.Margin.Left, VersionBorder.Margin.Top - 30, VersionBorder.Margin.Right, VersionBorder.Margin.Bottom), VersionBorder.Margin, 0.75);
            Fade(VersionText, 0, 1, 0.5);
            Move(VersionText, new Thickness(VersionText.Margin.Left, VersionText.Margin.Top - 30, VersionText.Margin.Right, VersionText.Margin.Bottom), VersionText.Margin, 0.75);
            await Task.Delay(100);
            Fade(Minimise, 0, 1, 0.5);
            Move(Minimise, new Thickness(Minimise.Margin.Left, Minimise.Margin.Top - 30, Minimise.Margin.Right, Minimise.Margin.Bottom), Minimise.Margin, 0.75);
            await Task.Delay(100);
            Fade(CloseWindow, 0, 1, 0.5);
            Move(CloseWindow, new Thickness(CloseWindow.Margin.Left, CloseWindow.Margin.Top - 30, CloseWindow.Margin.Right, CloseWindow.Margin.Bottom), CloseWindow.Margin, 0.75);
            await Task.Delay(100);
            Fade(StatusText, 0, 1, 0.5);
            Move(StatusText, new Thickness(StatusText.Margin.Left, StatusText.Margin.Top + 17, StatusText.Margin.Right, StatusText.Margin.Bottom), StatusText.Margin, 0.75);
            await Task.Delay(100);
            Fade(WebsiteIcon, 0, 1, 0.5);
            Move(WebsiteIcon, new Thickness(WebsiteIcon.Margin.Left, WebsiteIcon.Margin.Top + 17, WebsiteIcon.Margin.Right, WebsiteIcon.Margin.Bottom), WebsiteIcon.Margin, 0.75);
            await Task.Delay(100);
            Fade(TelegramIcon, 0, 1, 0.5);
            Move(TelegramIcon, new Thickness(TelegramIcon.Margin.Left, TelegramIcon.Margin.Top + 17, TelegramIcon.Margin.Right, TelegramIcon.Margin.Bottom), TelegramIcon.Margin, 0.75);
            await Task.Delay(100);
            Fade(DiscordIcon, 0, 1, 0.5);
            Move(DiscordIcon, new Thickness(DiscordIcon.Margin.Left, DiscordIcon.Margin.Top + 17, DiscordIcon.Margin.Right, DiscordIcon.Margin.Bottom), DiscordIcon.Margin, 0.75);
            await Task.Delay(100);
            Fade(GitHubIcon, 0, 1, 0.5);
            Move(GitHubIcon, new Thickness(GitHubIcon.Margin.Left, GitHubIcon.Margin.Top + 17, GitHubIcon.Margin.Right, GitHubIcon.Margin.Bottom), GitHubIcon.Margin, 0.75);
        }

        // ---------------- //
        // ** RESTART MGR ** //
        // ---------------- //

        [StructLayout(LayoutKind.Sequential)]
        private struct RM_UNIQUE_PROCESS
        {
            public int dwProcessId;
            public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct RM_PROCESS_INFO
        {
            public RM_UNIQUE_PROCESS Process;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string strAppName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
            public string strServiceShortName;
            public int ApplicationType;
            public uint AppStatus;
            public uint TSSessionId;
            [MarshalAs(UnmanagedType.Bool)]
            public bool bRestartable;
        }

        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, string strSessionKey);

        [DllImport("rstrtmgr.dll")]
        private static extern int RmEndSession(uint pSessionHandle);

        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        private static extern int RmRegisterResources(uint pSessionHandle, uint nFiles, string[] rgsFilenames, uint nApplications, RM_UNIQUE_PROCESS[]? rgApplications, uint nServices, string[]? rgsServiceNames);

        [DllImport("rstrtmgr.dll")]
        private static extern int RmGetList(uint dwSessionHandle, out uint pnProcInfoNeeded, ref uint pnProcInfo, [In, Out] RM_PROCESS_INFO[]? rgAffectedApps, ref uint lpdwRebootReasons);
    }
}