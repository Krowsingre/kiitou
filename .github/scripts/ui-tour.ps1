# Drives the published Kiitou.exe through every view and all fourteen themes on the build
# runner, checks that each view really appears, and saves a screenshot of each.
# Runs under Windows PowerShell 5.1 (UI Automation assemblies are built in there).
param(
    [Parameter(Mandatory = $true)][string]$Exe,
    [Parameter(Mandatory = $true)][string]$ShotDir
)
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms, System.Drawing
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class KiitouTourNative {
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr window, out Rect rect);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr window, int x, int y, int width, int height, bool repaint);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, int dx, int dy, uint data, UIntPtr extra);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr window);
    public static bool IsVisible(IntPtr window) { return IsWindowVisible(window); }
    public static void LeftDown() { mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero); }
    public static void LeftUp() { mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero); }

    private delegate bool EnumProc(IntPtr window, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumProc callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, System.Text.StringBuilder text, int capacity);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, System.Text.StringBuilder text, int capacity);
    [DllImport("user32.dll")] private static extern int GetDlgCtrlID(IntPtr window);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    private static string ClassOf(IntPtr window) {
        System.Text.StringBuilder text = new System.Text.StringBuilder(256);
        GetClassName(window, text, text.Capacity);
        return text.ToString();
    }

    private static string TextOf(IntPtr window) {
        System.Text.StringBuilder text = new System.Text.StringBuilder(4096);
        GetWindowText(window, text, text.Capacity);
        return text.ToString();
    }

    // The visible message box (window class #32770) belonging to a process, or zero.
    public static IntPtr FindDialog(int processId) {
        IntPtr found = IntPtr.Zero;
        EnumWindows(delegate(IntPtr window, IntPtr parameter) {
            uint owner;
            GetWindowThreadProcessId(window, out owner);
            if (owner == (uint)processId && IsWindowVisible(window) && ClassOf(window) == "#32770") {
                found = window;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    public static string DialogText(IntPtr dialog) {
        System.Text.StringBuilder all = new System.Text.StringBuilder();
        EnumChildWindows(dialog, delegate(IntPtr child, IntPtr parameter) {
            if (ClassOf(child) == "Static") { all.Append(TextOf(child)).Append(' '); }
            return true;
        }, IntPtr.Zero);
        return all.ToString();
    }

    // Presses the dialog button with the given caption (ignoring the accelerator mark).
    public static bool PressButton(IntPtr dialog, string caption) {
        IntPtr button = IntPtr.Zero;
        EnumChildWindows(dialog, delegate(IntPtr child, IntPtr parameter) {
            if (ClassOf(child) == "Button" && TextOf(child).Replace("&", "") == caption) {
                button = child;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        if (button == IntPtr.Zero) { return false; }
        const uint WM_COMMAND = 0x0111;
        return PostMessage(dialog, WM_COMMAND, (IntPtr)GetDlgCtrlID(button), button);
    }
}
"@

New-Item -ItemType Directory -Force $ShotDir | Out-Null
$ShotDir = (Resolve-Path $ShotDir).Path
$work = Join-Path ([System.IO.Path]::GetTempPath()) ("kiitou-tour-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force $work | Out-Null
$exeCopy = Join-Path $work "Kiitou.exe"
Copy-Item $Exe $exeCopy
# Kiitou keeps its settings in local application data; the tour points it at a folder of its own.
$data = Join-Path $work "data"
New-Item -ItemType Directory -Force $data | Out-Null
$env:KIITOU_DATA_DIR = $data
$env:KIITOU_NO_UPDATE_CHECK = "1"
$configPath = Join-Path $data "config.json"

function New-Assessment([string]$Status, [string[]]$Reasons, [string[]]$Warnings) {
    return [ordered]@{
        Status = $Status; Reasons = @($Reasons); Warnings = @($Warnings)
        AssessedUtc = (Get-Date).ToUniversalTime().AddHours(-1).ToString("o")
        HttpStatus = 200; CertificateSubject = "CN=example.com"; CertificateIssuer = "CN=Example CA"
        CertificateNotAfterUtc = (Get-Date).ToUniversalTime().AddDays(60).ToString("o")
        ConnectMilliseconds = 18.4; TotalMilliseconds = 96.2
    }
}

function Write-Config([string]$Color, [string]$Mode, [bool]$Tray) {
    $ids = @{}
    foreach ($name in "s1", "s2", "s3", "s4", "a1", "a2", "a3", "a4", "a5", "a6", "a7", "p1", "p2") { $ids[$name] = [guid]::NewGuid().ToString() }
    $verified = New-Assessment "ConnectionVerified" @("Connected on port 443 with a certificate that is trusted and valid for the hostname.", "The server replied with HTTP 200.", "The address is currently published in DNS for this hostname.") @("Reputation was not checked: No reputation service is configured.")
    $incomplete = New-Assessment "ConnectionWorksVerificationIncomplete" @("Connected on port 443 with a certificate that is trusted and valid for the hostname.", "The server replied with HTTP 200.") @("The address is not among those currently published in DNS for this hostname. On its own this is not evidence of a problem.")
    $failed = New-Assessment "FailedOrUnsafe" @("Connection failed: The connection attempt timed out.") @()
    $config = [ordered]@{
        SchemaVersion = 1
        Theme = [ordered]@{ Color = $Color; Mode = $Mode }
        Websites = @(
            [ordered]@{ Id = $ids.s1; Hostname = "example.com"; Addresses = @(
                [ordered]@{ Id = $ids.a1; IpAddress = "93.184.216.34"; LastAssessment = $verified },
                [ordered]@{ Id = $ids.a2; IpAddress = "151.101.1.69"; LastAssessment = $incomplete },
                [ordered]@{ Id = $ids.a3; IpAddress = "2606:2800:220:1:248:1893:25c8:1946"; LastAssessment = $failed }) },
            [ordered]@{ Id = $ids.s2; Hostname = "cdn.example.com"; Addresses = @(
                [ordered]@{ Id = $ids.a4; IpAddress = "2606:2800:220:1:248:1893:25c8:1947"; LastAssessment = $incomplete },
                [ordered]@{ Id = $ids.a5; IpAddress = "104.18.26.120" }) },
            [ordered]@{ Id = $ids.s3; Hostname = "update.example.com"; Addresses = @(
                [ordered]@{ Id = $ids.a6; IpAddress = "104.18.27.120" }) },
            [ordered]@{ Id = $ids.s4; Hostname = "media.example.com"; Addresses = @(
                [ordered]@{ Id = $ids.a7; IpAddress = "151.101.65.69"; LastAssessment = $failed }) })
        Profiles = @(
            [ordered]@{ Id = $ids.p1; Name = "Default"; Selections = @() },
            [ordered]@{ Id = $ids.p2; Name = "Gaming"; LastSavedUtc = (Get-Date).ToUniversalTime().AddDays(-2).ToString("o"); Selections = @(
                [ordered]@{ WebsiteId = $ids.s1; Enabled = $true; SelectedIpv4Id = $ids.a1; SelectedIpv6Id = $ids.a3 },
                [ordered]@{ WebsiteId = $ids.s2; Enabled = $true; SelectedIpv6Id = $ids.a4 },
                [ordered]@{ WebsiteId = $ids.s4; Enabled = $true; SelectedIpv4Id = $ids.a7 }) })
        ActiveProfileId = $ids.p2
        Settings = [ordered]@{ MinimizeToTray = $Tray }
    }
    [System.IO.File]::WriteAllText($configPath, ($config | ConvertTo-Json -Depth 10))
}

function Start-Kiitou {
    $process = Start-Process $exeCopy -PassThru
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt 90) {
        $process.Refresh()
        if ($process.HasExited -or $process.MainWindowHandle -ne 0) { break }
        Start-Sleep -Milliseconds 250
    }
    $process.Refresh()
    if ($process.HasExited) { throw "Kiitou exited at startup with code $($process.ExitCode)" }
    if ($process.MainWindowTitle -notlike "Kiitou*Host Mapping Manager") {
        Save-Shot $process "failure-startup"
        throw "Unexpected window title '$($process.MainWindowTitle)'"
    }
    Start-Sleep -Milliseconds 900
    return $process
}

function Stop-Kiitou($process) {
    if (-not $process.HasExited) {
        [void]$process.CloseMainWindow()
        if (-not $process.WaitForExit(8000)) { $process.Kill(); throw "Kiitou did not close when asked" }
    }
    if ($process.ExitCode -ne 0) { throw "Kiitou closed with exit code $($process.ExitCode)" }
}

function Save-Shot($process, [string]$name) {
    try {
        [void][KiitouTourNative]::SetForegroundWindow($process.MainWindowHandle)
        Start-Sleep -Milliseconds 250
        $rect = New-Object KiitouTourNative+Rect
        [void][KiitouTourNative]::GetWindowRect($process.MainWindowHandle, [ref]$rect)
        $width = [Math]::Max(1, $rect.Right - $rect.Left); $height = [Math]::Max(1, $rect.Bottom - $rect.Top)
        $bitmap = New-Object System.Drawing.Bitmap $width, $height
        $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
        $graphics.CopyFromScreen($rect.Left, $rect.Top, 0, 0, (New-Object System.Drawing.Size $width, $height))
        $bitmap.Save((Join-Path $ShotDir "$name.png"), [System.Drawing.Imaging.ImageFormat]::Png)
        $graphics.Dispose(); $bitmap.Dispose()
    } catch {
        Write-Host "  screenshot '$name' not captured: $($_.Exception.Message)"
    }
}

function Find-ById($process, [string]$automationId) {
    $root = [System.Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle)
    $condition = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $automationId)
    return $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}

# The window re-reads the hosts file when another page is shown; selecting the page already
# shown does nothing, so go to another page and back.
function Refresh-View($process) {
    Select-Nav $process "NavWebsites"
    Select-Nav $process "NavHome"
}

function Find-ByName($process, [string]$name) {
    $root = [System.Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle)
    $condition = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::NameProperty, $name)
    return $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}

function Select-Filter($process, [string]$name) {
    $box = Find-ById $process "FilterBox"
    $box.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Start-Sleep -Milliseconds 400
    $condition = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::NameProperty, $name)
    $item = $box.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
    if ($null -eq $item) { Save-Shot $process "failure"; throw "The Home filter has no '$name' choice" }
    $item.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $box.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Collapse()
    Start-Sleep -Milliseconds 600
}

# Finds one of Kiitou's own windows (not a message box) with the given title.
function Find-Window($process, [string]$title, [int]$seconds = 20) {
    $byName = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, $title)
    $isWindow = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Window)
    $ofProcess = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $process.Id)
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt $seconds) {
        $main = [System.Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle)
        $found = $main.FindFirst([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.AndCondition($byName, $isWindow)))
        if ($null -eq $found) {
            $found = [System.Windows.Automation.AutomationElement]::RootElement.FindFirst([System.Windows.Automation.TreeScope]::Children,
                (New-Object System.Windows.Automation.AndCondition($byName, $isWindow, $ofProcess)))
        }
        if ($null -ne $found) { return $found }
        Start-Sleep -Milliseconds 300
    }
    Save-Shot $process "failure"
    throw "The '$title' window did not appear"
}

function Invoke-InWindow($window, [string]$name) {
    $condition = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, $name)
    $button = $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
    if ($null -eq $button) { throw "The window has no '$name' button" }
    $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

# All the text shown in a Kiitou window, joined: its heading and body.
function Get-WindowText($window) {
    $isText = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text)
    $parts = foreach ($element in $window.FindAll([System.Windows.Automation.TreeScope]::Descendants, $isText)) { $element.Current.Name }
    return ($parts -join "`n")
}

# Answers Kiitou's choice window with the named button, waits for it to close, and returns its text.
function Answer-Choice($process, [string]$button, [string]$shot = $null) {
    $window = Find-Window $process "Kiitou"
    $text = Get-WindowText $window
    if ($shot) { Save-Shot $process $shot }
    Invoke-InWindow $window $button
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt 10) {
        try { [void]$window.Current.Name } catch { return $text }
        Start-Sleep -Milliseconds 200
    }
    return $text
}

function Assert-Alive($process, [string]$after) {
    $process.Refresh()
    if ($process.HasExited) { throw "Kiitou exited after: $after (exit code $($process.ExitCode))" }
    if ($process.MainWindowTitle -like "*error*") { Save-Shot $process "failure"; throw "Kiitou showed an error after: $after" }
}

$views = @(
    @{ Nav = "NavHome"; Control = "HomeGrid"; Name = "1-home" },
    @{ Nav = "NavWebsites"; Control = "WebsiteList"; Name = "2-websites" },
    @{ Nav = "NavProfiles"; Control = "ProfileGrid"; Name = "3-profiles" },
    @{ Nav = "NavDiscovery"; Control = "TestGrid"; Name = "4-inspector" },
    @{ Nav = "NavNetwork"; Control = "LogGrid"; Name = "5-network" },
    @{ Nav = "NavHosts"; Control = "HostsText"; Name = "6-hosts-file" },
    @{ Nav = "NavSettings"; Control = "TrayOption"; Name = "7-settings" }
)

Write-Host "== Every view (purple, dark)"
Write-Config "purple" "dark" $false
$p = Start-Kiitou
foreach ($view in $views) {
    $nav = Find-ById $p $view.Nav
    if ($null -eq $nav) { throw "Navigation item $($view.Nav) was not found" }
    $nav.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Start-Sleep -Milliseconds 700
    Assert-Alive $p "opening $($view.Name)"
    $control = Find-ById $p $view.Control
    if ($null -eq $control -or $control.Current.IsOffscreen) { Save-Shot $p "failure"; throw "View $($view.Name) did not appear" }
    Save-Shot $p "view-$($view.Name)"
    Write-Host "  $($view.Name) ok"
}

Write-Host "== Restore Settings dialog"
(Find-ById $p "RestoreSettingsLink").GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
Start-Sleep -Milliseconds 1200
Assert-Alive $p "opening Restore Settings"
Save-Shot $p "restore-settings"
function Find-RestoreDialog($process) {
    $condition = New-Object System.Windows.Automation.AndCondition(
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $process.Id)),
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, "Restore Settings")))
    $found = [System.Windows.Automation.AutomationElement]::RootElement.FindFirst([System.Windows.Automation.TreeScope]::Children, $condition)
    if ($null -eq $found) {
        $main = [System.Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle)
        $found = $main.FindFirst([System.Windows.Automation.TreeScope]::Children,
            (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, "Restore Settings")))
    }
    return $found
}
$dialog = Find-RestoreDialog $p
if ($null -eq $dialog) { Save-Shot $p "failure"; throw "The Restore Settings dialog did not open" }
$cancel = $dialog.FindFirst([System.Windows.Automation.TreeScope]::Descendants,
    (New-Object System.Windows.Automation.AndCondition(
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)),
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, "Cancel")))))
$cancel.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
Start-Sleep -Milliseconds 600
if ($null -ne (Find-RestoreDialog $p)) { Save-Shot $p "failure"; throw "The Restore Settings dialog did not close with Cancel" }
Write-Host "  opened, listed the saved copies, and closed with Cancel"

Write-Host "== Default menu order"
$navNames = @("NavHome", "NavWebsites", "NavDiscovery", "NavProfiles", "NavNetwork", "NavHosts", "NavSettings")
function Get-NavOrder($process) {
    $items = foreach ($name in $navNames) {
        $element = Find-ById $process $name
        [pscustomobject]@{ Name = $name; Top = $element.Current.BoundingRectangle.Top }
    }
    return @($items | Sort-Object Top | ForEach-Object Name)
}
$order = Get-NavOrder $p
if (($order -join ",") -ne ($navNames -join ",")) { throw "Unexpected default menu order: $($order -join ', ')" }
Write-Host "  $($order -join ', ')"

Write-Host "== Dragging a menu item"
$settingsRect = (Find-ById $p "NavSettings").Current.BoundingRectangle
$homeRect = (Find-ById $p "NavHome").Current.BoundingRectangle
[void][KiitouTourNative]::SetForegroundWindow($p.MainWindowHandle)
$x = [int]($settingsRect.Left + $settingsRect.Width / 2)
[void][KiitouTourNative]::SetCursorPos($x, [int]($settingsRect.Top + $settingsRect.Height / 2))
Start-Sleep -Milliseconds 200
[KiitouTourNative]::LeftDown()
$fromY = [int]($settingsRect.Top + $settingsRect.Height / 2)
$toY = [int]($homeRect.Top + 4)
for ($y = $fromY; $y -ge $toY; $y -= 6) {
    [void][KiitouTourNative]::SetCursorPos($x, $y)
    Start-Sleep -Milliseconds 15
}
[void][KiitouTourNative]::SetCursorPos($x, $toY)
Start-Sleep -Milliseconds 200
[KiitouTourNative]::LeftUp()
Start-Sleep -Milliseconds 600
Assert-Alive $p "dragging a menu item"
$order = Get-NavOrder $p
if ($order[0] -ne "NavSettings") { Save-Shot $p "failure"; throw "Dragging Settings to the top did not move it (order: $($order -join ', '))" }
$shown = Find-ById $p "TrayOption"
if ($null -eq $shown -or $shown.Current.IsOffscreen) { Save-Shot $p "failure"; throw "After dragging Settings, its page should still be shown" }
Save-Shot $p "menu-reordered"
$savedOrder = (Get-Content $configPath -Raw | ConvertFrom-Json).Settings.NavOrder
if ($savedOrder[0] -ne "settings") { throw "The new menu order was not saved (saved: $($savedOrder -join ', '))" }
Stop-Kiitou $p
$p = Start-Kiitou
$order = Get-NavOrder $p
if ($order[0] -ne "NavSettings") { throw "The menu order was not kept after restarting (order: $($order -join ', '))" }
Write-Host "  Settings dragged to the top; order saved and kept after a restart"
Stop-Kiitou $p
Write-Config "purple" "dark" $false
$p = Start-Kiitou

Write-Host "== Only one copy of Kiitou"
function Test-SecondCopy($first, [string]$situation) {
    $second = Start-Process $exeCopy -PassThru
    if (-not $second.WaitForExit(30000)) { $second.Kill(); throw "A second copy kept running ($situation)" }
    if ($second.ExitCode -ne 0) { throw "The second copy ended with exit code $($second.ExitCode) ($situation)" }
    $first.Refresh()
    if ($first.HasExited) { throw "The running copy closed when a second was started ($situation)" }
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt 10) {
        if ([KiitouTourNative]::IsVisible($first.MainWindowHandle) -and -not [KiitouTourNative]::IsIconic($first.MainWindowHandle)) { break }
        Start-Sleep -Milliseconds 200
    }
    if (-not [KiitouTourNative]::IsVisible($first.MainWindowHandle) -or [KiitouTourNative]::IsIconic($first.MainWindowHandle)) {
        Save-Shot $first "failure"
        throw "The running copy was not brought forward ($situation)"
    }
    $copies = @(Get-Process Kiitou -ErrorAction SilentlyContinue | Where-Object { $_.Id -ne $first.Id -and -not $_.HasExited })
    if ($copies.Count -ne 0) { throw "More than one Kiitou is running ($situation)" }
}
Test-SecondCopy $p "while Kiitou is open"
[void][KiitouTourNative]::ShowWindow($p.MainWindowHandle, 6)
Start-Sleep -Milliseconds 600
if (-not [KiitouTourNative]::IsIconic($p.MainWindowHandle)) { throw "Kiitou could not be minimized for the test" }
Test-SecondCopy $p "while Kiitou is minimized"
Write-Host "  a second copy closes at once and brings the running one forward, also when it is minimized"
Stop-Kiitou $p

Write-Config "purple" "dark" $true
$p = Start-Kiitou
$handle = $p.MainWindowHandle
[void][KiitouTourNative]::ShowWindow($handle, 6)
$sw = [System.Diagnostics.Stopwatch]::StartNew()
while ($sw.Elapsed.TotalSeconds -lt 10 -and [KiitouTourNative]::IsVisible($handle)) { Start-Sleep -Milliseconds 200 }
if ([KiitouTourNative]::IsVisible($handle)) { throw "With the tray option on, minimizing should hide Kiitou in the system tray" }
$second = Start-Process $exeCopy -PassThru
if (-not $second.WaitForExit(30000)) { $second.Kill(); throw "A second copy kept running (Kiitou in the system tray)" }
$sw = [System.Diagnostics.Stopwatch]::StartNew()
while ($sw.Elapsed.TotalSeconds -lt 10 -and -not [KiitouTourNative]::IsVisible($handle)) { Start-Sleep -Milliseconds 200 }
if (-not [KiitouTourNative]::IsVisible($handle) -or [KiitouTourNative]::IsIconic($handle)) { Save-Shot $p "failure"; throw "Kiitou was not brought back from the system tray" }
Save-Shot $p "single-instance-from-tray"
Write-Host "  opening Kiitou again brings it back from the system tray"
Stop-Kiitou $p
Write-Config "purple" "dark" $false
$p = Start-Kiitou

Write-Host "== Layout and spacing rules"
Stop-Kiitou $p
$report = Join-Path $work "layout-report.txt"
$check = Start-Process $exeCopy -ArgumentList "--layout-check", "`"$report`"" -PassThru
if (-not $check.WaitForExit(120000)) { $check.Kill(); throw "The layout check did not finish" }
if (Test-Path $report) { Get-Content $report | ForEach-Object { Write-Host "  $_" } }
if ($check.ExitCode -ne 0) { throw "The layout check found problems (exit code $($check.ExitCode))" }
$p = Start-Kiitou

Write-Host "== Fixed window size"
(Find-ById $p "NavHome").GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
$rect = New-Object KiitouTourNative+Rect
[void][KiitouTourNative]::GetWindowRect($p.MainWindowHandle, [ref]$rect)
$w = $rect.Right - $rect.Left; $h = $rect.Bottom - $rect.Top
if ($w -ne 1040 -or $h -ne 622) { throw "Window opened at $w x $h instead of 1040 x 622" }
foreach ($attempt in @(@(300, 200), @(1600, 1000))) {
    [void][KiitouTourNative]::MoveWindow($p.MainWindowHandle, 20, 20, $attempt[0], $attempt[1], $true)
    Start-Sleep -Milliseconds 500
    [void][KiitouTourNative]::GetWindowRect($p.MainWindowHandle, [ref]$rect)
    $w = $rect.Right - $rect.Left; $h = $rect.Bottom - $rect.Top
    if ($w -ne 1040 -or $h -ne 622) { throw "Window changed size to $w x $h when asked for $($attempt[0]) x $($attempt[1])" }
}
Write-Host "  window stays at 1040 x 622"
Stop-Kiitou $p
$saved = Get-Content $configPath -Raw | ConvertFrom-Json
if ($saved.Websites.Count -ne 4 -or $saved.Profiles.Count -ne 2) { throw "Configuration changed during the tour" }

Write-Host "== Update window stages (design preview)"
$homeShot = Join-Path $ShotDir "view-1-home.png"
foreach ($stage in "downloading", "installing", "error") {
    $preview = Start-Process $exeCopy -ArgumentList "--update-preview", $stage, "`"$homeShot`"", "purple", "dark" -PassThru
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt 60) {
        $preview.Refresh()
        if ($preview.HasExited -or $preview.MainWindowHandle -ne 0) { break }
        Start-Sleep -Milliseconds 250
    }
    if ($preview.HasExited) { throw "The update window preview exited (stage $stage, exit code $($preview.ExitCode))" }
    if ($preview.MainWindowTitle -notlike "Kiitou*Updating") { throw "Unexpected update window title '$($preview.MainWindowTitle)'" }
    Start-Sleep -Milliseconds 900
    Save-Shot $preview "update-$stage"
    [void]$preview.CloseMainWindow()
    if (-not $preview.WaitForExit(8000)) { $preview.Kill() }
    Write-Host "  $stage ok"
}

Write-Host "== All fourteen themes"
foreach ($color in "purple", "blue", "green", "gold", "red", "silver", "teal") {
    foreach ($mode in "dark", "light") {
        Write-Config $color $mode $false
        $p = Start-Kiitou
        Assert-Alive $p "starting with $color/$mode"
        Save-Shot $p "theme-$color-$mode"
        Stop-Kiitou $p
        Write-Host "  $color/$mode ok"
    }
}

Write-Host "== Notification-area icon option"
Write-Config "teal" "dark" $true
$p = Start-Kiitou
Assert-Alive $p "starting with the notification-area icon enabled"
Stop-Kiitou $p

function Invoke-Button($process, [string]$automationId) {
    $element = Find-ById $process $automationId
    if ($null -eq $element) { Save-Shot $process "failure"; throw "Button $automationId was not found" }
    $element.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

# Waits for a message box of the application, presses the named button and returns the box's text.
function Click-Dialog($process, [string]$button, [int]$seconds = 60) {
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt $seconds) {
        $process.Refresh()
        if ($process.HasExited) { throw "Kiitou exited while waiting for a '$button' dialog" }
        $dialog = [KiitouTourNative]::FindDialog($process.Id)
        if ($dialog -ne [IntPtr]::Zero) {
            $message = [KiitouTourNative]::DialogText($dialog)
            if ([KiitouTourNative]::PressButton($dialog, $button)) {
                # Wait for this box to close before looking for the next one.
                $closing = [System.Diagnostics.Stopwatch]::StartNew()
                while ($closing.Elapsed.TotalSeconds -lt 10 -and [KiitouTourNative]::FindDialog($process.Id) -eq $dialog) {
                    Start-Sleep -Milliseconds 100
                }
                return $message
            }
            Save-Shot $process "failure"
            throw "The dialog has no '$button' button. Its text: $message"
        }
        Start-Sleep -Milliseconds 250
    }
    Save-Shot $process "failure"
    throw "A dialog with a '$button' button did not appear"
}

function Get-Button($process) { return (Find-ById $process "ApplyText").Current.Name }

function Select-Nav($process, [string]$automationId) {
    (Find-ById $process $automationId).GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Start-Sleep -Milliseconds 600
}

# Waits until a condition holds, or fails with the given description.
function Wait-Until([scriptblock]$condition, [string]$description, $process, [int]$seconds = 45) {
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt $seconds) {
        if (& $condition) { return }
        Start-Sleep -Milliseconds 300
    }
    Save-Shot $process "failure"
    throw "Timed out waiting for: $description"
}

function Assert-NoDialog($process, [string]$after) {
    Start-Sleep -Milliseconds 500
    $dialog = [KiitouTourNative]::FindDialog($process.Id)
    if ($dialog -ne [IntPtr]::Zero) {
        Save-Shot $process "failure"
        throw "An unexpected message box appeared after ${after}: $([KiitouTourNative]::DialogText($dialog))"
    }
}

Write-Host "== End to end through the user interface (build runner only)"
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$elevated = ([Security.Principal.WindowsPrincipal]$identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if ($env:GITHUB_ACTIONS -eq "true" -and $elevated) {
    $hostsPath = Join-Path $env:SystemRoot "System32\drivers\etc\hosts"
    function Get-HostsText { [System.Text.Encoding]::GetEncoding(28591).GetString([System.IO.File]::ReadAllBytes($hostsPath)) }
    function Get-ManagedCount { @(Select-String -Path $hostsPath -Pattern "# Kiitou$").Count }
    function Set-HostsText([string]$text) { [System.IO.File]::WriteAllBytes($hostsPath, [System.Text.Encoding]::GetEncoding(28591).GetBytes($text)) }
    function Get-Badge { (Find-ById $p "StateText").Current.Name }
    $hostsBefore = Get-HostsText
    if ((Get-ManagedCount) -ne 0) { throw "The runner's hosts file already contains Kiitou entries" }
    $p = $null
    # Whatever happens below, even a failed check, the runner's hosts file is put back.
    try {

    Write-Config "purple" "dark" $false
    $p = Start-Kiitou
    if ((Get-Button $p) -ne "Apply Profile") { throw "Expected the button to read 'Apply Profile', saw '$(Get-Button $p)'" }
    if (-not (Find-ById $p "ProfilePicker").Current.IsEnabled) { throw "The profile list should be free while nothing is applied" }

    # A website whose IPv4 address works but whose IPv6 address failed must show the failure.
    if ($null -eq (Find-ByName $p "Partial Failure (IPv6)")) { Save-Shot $p "failure"; throw "Home did not show 'Partial Failure (IPv6)' for example.com" }
    Select-Filter $p "Failed or Unsafe"
    if ($null -eq (Find-ByName $p "Partial Failure (IPv6)")) { Save-Shot $p "failure"; throw "The 'Failed or Unsafe' filter left out the partly failed website" }
    if ($null -ne (Find-ByName $p "cdn.example.com")) { Save-Shot $p "failure"; throw "The 'Failed or Unsafe' filter showed a website with no failed address" }
    Save-Shot $p "e2e-0-failed-filter"
    Select-Filter $p "All websites"
    Write-Host "  Home shows 'Partial Failure (IPv6)' and the Failed filter includes it"

    # Apply from another view: Kiitou first warns about the failed and untested addresses, then
    # writes the profile and returns to Home.
    Select-Nav $p "NavWebsites"
    Invoke-Button $p "ApplyButton"
    $warning = Answer-Choice $p "Apply Anyway" "e2e-0b-warnings"
    if ($warning -notlike "*issues need your attention*") { throw "The warning before applying did not count the issues: $warning" }
    if ($warning -notlike "*could not be connected*" -and $warning -notlike "*failed*") { throw "The warning before applying did not mention the failed addresses: $warning" }
    if ($warning -notlike "*could not be confirmed*") { throw "The warning before applying did not mention the incomplete address: $warning" }
    Wait-Until { (Get-ManagedCount) -eq 4 } "4 managed hosts entries after applying" $p
    Wait-Until { (Get-Button $p) -eq "Disable Profile" } "button 'Disable Profile' after applying" $p
    Assert-NoDialog $p "applying"
    $homeGrid = Find-ById $p "HomeGrid"
    if ($null -eq $homeGrid -or $homeGrid.Current.IsOffscreen) { Save-Shot $p "failure"; throw "Apply did not return to Home" }
    if ((Find-ById $p "ProfilePicker").Current.IsEnabled) { throw "The profile list should be locked while a profile is applied" }
    $footer = (Find-ById $p "FooterMessage").Current.Name
    if ($footer -notlike "Applied*Gaming*4 mappings*") { throw "Unexpected footer after applying: $footer" }
    $resolved = [System.Net.Dns]::GetHostAddresses("media.example.com") | ForEach-Object { $_.ToString() }
    if ($resolved -notcontains "151.101.65.69") { throw "Windows did not resolve the applied mapping (got: $resolved)" }
    if (-not (Get-HostsText).StartsWith($hostsBefore.TrimEnd("`r", "`n"))) { throw "Unrelated hosts content changed while applying" }
    # After applying, Kiitou asks Windows about its lines and reports it in the footer. What the
    # runner returns is printed rather than assumed.
    try {
        Wait-Until { (Find-ById $p "FooterMessage").Current.Name -like "*Windows*" } "the Windows check reported in the footer after applying" $p 60
    } catch {
        Write-Host "  footer: $((Find-ById $p 'FooterMessage').Current.Name)"
        Select-Nav $p "NavHosts"
        Write-Host "  hosts page: $((Find-ById $p 'HostsSummary').Current.Name)"
        Write-Host "  check note: $((Find-ById $p 'HostsCheckNote').Current.Name)"
        Save-Shot $p "failure-hosts-page"
        throw
    }
    Write-Host "  footer after the Windows check: $((Find-ById $p 'FooterMessage').Current.Name)"
    Save-Shot $p "e2e-1-applied"
    Write-Host "  applied through the UI: 4 mappings written, resolved by Windows, returned to Home, profile list locked"

    # Kiitou's own line changed outside Kiitou, with Kiitou open and nothing clicked: the watcher
    # notices, the notice strip appears and the badge changes within the normal target (5 seconds).
    $applied = Get-HostsText
    $changed = $applied.Replace("151.101.65.69 media.example.com", "151.101.65.70 media.example.com")
    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    Set-HostsText $changed
    Wait-Until { (Get-Button $p) -eq "Reapply Profile" } "button 'Reapply Profile' after an outside change, with no click" $p 20
    $seconds = [Math]::Round($watch.Elapsed.TotalSeconds, 1)
    Write-Host "  outside change shown after $seconds s, with no click"
    if ($seconds -gt 5) { Save-Shot $p "failure"; throw "The outside change took $seconds s to show; the target is 5 s" }
    $noticeText = (Find-ById $p "NoticeText").Current.Name
    if ($noticeText -notlike "*applied address was changed outside Kiitou*") { Save-Shot $p "failure"; throw "Unexpected notice: '$noticeText'" }
    if ((Get-Badge) -ne "Profile Modified") { throw "Expected the badge 'Profile Modified', saw '$(Get-Badge)'" }
    if ((Find-ById $p "ProfilePicker").Current.IsEnabled) { throw "The profile list must stay locked while Kiitou's lines are changed" }
    if ((Get-HostsText) -cne $changed) { throw "Kiitou changed the hosts file on its own after an outside change" }
    Save-Shot $p "e2e-1b-modified"

    # The file changes again while the choice window is open: choosing Reapply then writes nothing.
    $modified = Get-HostsText
    Invoke-Button $p "ApplyButton"
    $choice = Find-Window $p "Kiitou"
    $changedWhileOpen = $modified.TrimEnd("`r", "`n") + "`r`n10.0.0.5 printer.lan`r`n"
    Set-HostsText $changedWhileOpen
    Invoke-InWindow $choice "Reapply Profile"
    $refused = Click-Dialog $p "OK"
    if ($refused -notlike "*changed while you were reviewing*") { throw "Expected a refusal because the file changed during review, saw: $refused" }
    if ((Get-HostsText) -cne $changedWhileOpen) { throw "Kiitou wrote the hosts file although it changed while the choice was open" }
    Set-HostsText $modified
    Refresh-View $p
    Wait-Until { (Get-Button $p) -eq "Reapply Profile" } "button 'Reapply Profile' after the refused reapply" $p
    Write-Host "  a change made while the choice window was open stopped the reapply; nothing was written"

    # Reapply: the choice window shows the difference, then the saved profile is written again.
    Invoke-Button $p "ApplyButton"
    $difference = Answer-Choice $p "Reapply Profile" "e2e-1c-reapply-choice"
    if ($difference -notlike "*151.101.65.70*") { throw "The choice window did not show the changed line: $difference" }
    [void](Answer-Choice $p "Apply Anyway")
    Wait-Until { (Get-HostsText).Contains("151.101.65.69 media.example.com # Kiitou") } "the original mapping written again" $p
    Wait-Until { (Get-Button $p) -eq "Disable Profile" } "button 'Disable Profile' after reapplying" $p
    if ((Get-Badge) -notlike "Profile Active*") { throw "Expected the badge 'Profile Active' after reapplying, saw '$(Get-Badge)'" }
    Wait-Until { (Find-ById $p "FooterMessage").Current.Name -like "*Windows*" } "the Windows check after reapplying" $p 60
    $activeBadge = Get-Badge
    Write-Host "  outside change noticed with no click, shown as Profile Modified, and reapplied through the choice window; badge now '$activeBadge'"

    # A line Kiitou didn't write maps the same hostname elsewhere: still applied, one more issue, and a notice.
    $applied = Get-HostsText
    $withConflict = $applied.TrimEnd("`r", "`n") + "`r`n203.0.113.50 media.example.com`r`n"
    Set-HostsText $withConflict
    Wait-Until { $n = Find-ById $p "NoticeText"; $null -ne $n -and $n.Current.Name -like "*Another hosts entry maps media.example.com*" } "the notice about the conflicting line" $p 20
    Wait-Until { (Get-Badge) -like "Profile Active $([char]0x00B7) *issue*" -and (Get-Badge) -ne $activeBadge } "the badge to count the conflicting line" $p 20
    if ((Get-Button $p) -ne "Disable Profile") { throw "A conflict must not change the button, saw '$(Get-Button $p)'" }
    if ((Get-HostsText) -cne $withConflict) { throw "Kiitou rewrote the hosts file after a conflicting line was added" }
    Save-Shot $p "e2e-1d-conflict"
    Start-Sleep -Seconds 3
    Select-Nav $p "NavHosts"
    $windowsLine = ((Find-ById $p "HostsSummary").Current.Name -split "`n") | Where-Object { $_ -like "Windows*" }
    Write-Host "  conflicting line: badge '$(Get-Badge)'; $windowsLine"
    Save-Shot $p "e2e-1d-hosts-page"
    Select-Nav $p "NavHome"
    Set-HostsText $applied
    Wait-Until { $n = Find-ById $p "NoticeText"; $null -eq $n -or $n.Current.Name -notlike "*Another hosts entry*" } "the conflict notice to clear" $p 20
    Wait-Until { (Get-Badge) -like "Profile Active*" } "the badge 'Profile Active' once the conflict is gone" $p

    # A line for another name: no notice, and nothing rewritten.
    $unrelated = $applied.TrimEnd("`r", "`n") + "`r`n10.0.0.6 unrelated.lan`r`n"
    Set-HostsText $unrelated
    Start-Sleep -Seconds 3
    $n = Find-ById $p "NoticeText"
    if ($null -ne $n -and $n.Current.Name -notlike "*Windows returned*") { Save-Shot $p "failure"; throw "An unrelated line produced a notice: $($n.Current.Name)" }
    if ((Get-HostsText) -cne $unrelated) { throw "Kiitou rewrote the hosts file after an unrelated change" }
    if ((Get-Button $p) -ne "Disable Profile") { throw "An unrelated line changed the button to '$(Get-Button $p)'" }
    Set-HostsText $applied
    Write-Host "  unrelated line: no notice, nothing rewritten"

    # The hosts file can't be read: nothing is offered and the profile stays locked.
    $lock = [System.IO.File]::Open($hostsPath, [System.IO.FileMode]::Open, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
    try {
        Refresh-View $p
        Wait-Until { (Get-Badge) -eq "Hosts File Unavailable" } "the badge 'Hosts File Unavailable'" $p
        if ((Find-ById $p "ApplyButton").Current.IsEnabled) { throw "The header button must be disabled while the hosts file can't be read" }
        if ((Find-ById $p "ProfilePicker").Current.IsEnabled) { throw "The profile list must stay locked while the hosts file can't be read" }
        Save-Shot $p "e2e-1e-unavailable"
    } finally {
        $lock.Dispose()
    }
    Refresh-View $p
    Wait-Until { (Get-Button $p) -eq "Disable Profile" } "button 'Disable Profile' once the file is readable again" $p
    Write-Host "  unreadable hosts file shown as 'Hosts File Unavailable' with the button disabled"

    Write-Host "  unexpected termination"
    $p.Kill(); [void]$p.WaitForExit(5000)
    $p = Start-Kiitou
    if ((Get-Button $p) -ne "Disable Profile") { throw "State was not kept after an unexpected termination: '$(Get-Button $p)'" }
    $leftovers = @(Get-ChildItem $data -Force -Filter ".kiitou-*")
    if ($leftovers.Count -ne 0) { throw "Temporary files were left behind: $($leftovers.Name -join ', ')" }

    # Disable: removes the mappings and unlocks the profile list, with no message box.
    Invoke-Button $p "ApplyButton"
    Wait-Until { (Get-ManagedCount) -eq 0 } "no managed entries after disabling" $p
    Wait-Until { (Get-Button $p) -eq "Apply Profile" } "button 'Apply Profile' after disabling" $p
    Assert-NoDialog $p "disabling"
    if (-not (Find-ById $p "ProfilePicker").Current.IsEnabled) { throw "The profile list should unlock after disabling" }
    Write-Host "  disabled through the UI"

    Select-Nav $p "NavHosts"
    Invoke-Button $p "BackupBarRestore"
    [void](Click-Dialog $p "Yes")
    Wait-Until { (Get-ManagedCount) -eq 4 } "4 managed entries after restoring the latest backup" $p
    Wait-Until { (Get-Button $p) -eq "Disable Profile" } "button 'Disable Profile' after restore" $p
    Assert-NoDialog $p "restoring"
    Save-Shot $p "e2e-2-restored"
    Write-Host "  latest backup restored through the UI; profile recognised as applied again"

    Invoke-Button $p "ApplyButton"
    Wait-Until { (Get-ManagedCount) -eq 0 } "no managed entries after the final disable" $p
    Assert-NoDialog $p "the final disable"
    Stop-Kiitou $p

    $hostsAfter = Get-HostsText
    if (-not (($hostsAfter -ceq $hostsBefore) -or ($hostsAfter -ceq ($hostsBefore + "`r`n")) -or ($hostsAfter -ceq ($hostsBefore + "`n")))) {
        throw "The hosts file was not returned to its original content"
    }
    $backups = @(Get-ChildItem (Join-Path $data "backups") -Filter "hosts-*.bak")
    if ($backups.Count -lt 4 -or -not ($backups.Name -contains "hosts-original.bak")) { throw "Expected the original and at least three backups, found: $($backups.Name -join ', ')" }
    Write-Host "  hosts file returned to its original content; $($backups.Count) backups kept"
    } finally {
        if ($null -ne $p) {
            $p.Refresh()
            if (-not $p.HasExited) { $p.Kill(); [void]$p.WaitForExit(5000) }
        }
        $now = Get-HostsText
        if (-not (($now -ceq $hostsBefore) -or ($now -ceq ($hostsBefore + "`r`n")) -or ($now -ceq ($hostsBefore + "`n")))) {
            Set-HostsText $hostsBefore
            Write-Host "  the runner's hosts file was put back after a failure"
        }
    }
} else {
    Write-Host "  skipped (not an elevated build runner)"
}

Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
Write-Host "UI tour passed."
