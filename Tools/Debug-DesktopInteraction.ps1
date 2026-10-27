param([Parameter(Mandatory=$true)][string]$HostDirectory, [Parameter(Mandatory=$true)][string]$ReportDirectory)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing
$null = New-Item -ItemType Directory -Path $ReportDirectory -Force
$HostDirectory = (Resolve-Path -LiteralPath $HostDirectory).Path
if (-not (Test-Path -LiteralPath (Join-Path $HostDirectory '.desktop-interaction-host'))) { throw 'Use an isolated test host with the .desktop-interaction-host marker.' }
$null = New-Item -ItemType Directory -Path (Join-Path $HostDirectory 'Config'),(Join-Path $HostDirectory 'UserData') -Force
[IO.File]::WriteAllText((Join-Path $HostDirectory 'Config/Setting.ini'), "[setup]`nActiveGameBiz=genshin_cn`nWidth=1600`nHeight=900`nFullSize=0`nisPopup=False`n")
[IO.File]::WriteAllText((Join-Path $HostDirectory 'UserData/desktop-test-account'), (@{Name='UIA 测试账号';GameBiz='genshin_cn';Uid='999999999';Port='CN';MIHOYOSDK_ADL_PROD=''} | ConvertTo-Json),[Text.Encoding]::UTF8)
$ReportDirectory = (Resolve-Path -LiteralPath $ReportDirectory).Path
$results = New-Object System.Collections.Generic.List[object]
foreach ($marker in @('ready.json','stop','capture-request.json','capture-result.json')) { $markerPath = Join-Path $ReportDirectory $marker; if (Test-Path -LiteralPath $markerPath) { Remove-Item -LiteralPath $markerPath } }
$process = Start-Process dotnet -ArgumentList @('GenshinLauncherPlus.SmokeTests.dll','--desktop-host',$ReportDirectory) -WorkingDirectory $HostDirectory -WindowStyle Normal -PassThru
function Check($name, $condition) {
    $results.Add([pscustomobject]@{name=$name; passed=[bool]$condition})
    if (-not $condition) { throw "UI interaction failed: $name" }
}
function Find($name, $scope) {
    Add-Content -LiteralPath (Join-Path $ReportDirectory 'driver-progress.log') -Value ("Find: " + $name) -Encoding UTF8
    $condition = New-Object System.Windows.Automation.AndCondition(
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, [int]$process.Id)),
        (New-Object System.Windows.Automation.PropertyCondition($(if ($name -eq 'StartupSettingsFeedback') { [System.Windows.Automation.AutomationElement]::AutomationIdProperty } else { [System.Windows.Automation.AutomationElement]::NameProperty }), [string]$name)))
    $deadline = [Diagnostics.Stopwatch]::StartNew()
    do {
        $element = $null
        if ($null -eq $scope) {
            $ownWindows = [System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children,
                (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, [int]$process.Id)))
            foreach ($ownWindow in $ownWindows) {
                $element = $ownWindow.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
                if ($null -ne $element) { break }
            }
        } else { $element = $scope.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition) }
        if ($null -ne $element) { return $element }
        Start-Sleep -Milliseconds 150
    } while ($deadline.Elapsed.TotalSeconds -lt 8)
    throw "Control was not exposed to UI Automation: $name"
}
function Invoke($element) { ([System.Windows.Automation.InvokePattern]$element.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)).Invoke(); Start-Sleep -Milliseconds 350 }
function SetValue($element,$value) { ([System.Windows.Automation.ValuePattern]$element.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)).SetValue([string]$value); Start-Sleep -Milliseconds 150 }
function ReadValue($element) { ([System.Windows.Automation.ValuePattern]$element.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)).Current.Value }
function Screenshot($element,$name) {
    $resultFile = Join-Path $ReportDirectory 'capture-result.json'
    if (Test-Path -LiteralPath $resultFile) { Remove-Item -LiteralPath $resultFile }
    [IO.File]::WriteAllText((Join-Path $ReportDirectory 'capture-request.json'), (@{name=$name;hwnd=[long]$element.Current.NativeWindowHandle} | ConvertTo-Json))
    $deadline = [Diagnostics.Stopwatch]::StartNew()
    while (-not (Test-Path -LiteralPath $resultFile)) {
        if ($process.HasExited -or $deadline.Elapsed.TotalSeconds -gt 8) { throw 'Window render capture did not complete' }
        Start-Sleep -Milliseconds 100
    }
    $capture = Get-Content -Raw $resultFile | ConvertFrom-Json
    if (-not $capture.captured) { throw 'Window content could not be rendered' }
}
try {
    $deadline = [Diagnostics.Stopwatch]::StartNew()
    while (-not (Test-Path (Join-Path $ReportDirectory 'ready.json'))) {
        if ($process.HasExited -or $deadline.Elapsed.TotalSeconds -gt 20) { throw 'Desktop test host did not start' }
        Start-Sleep -Milliseconds 150
    }
    $ready = Get-Content -Raw (Join-Path $ReportDirectory 'ready.json') | ConvertFrom-Json
    $main = [System.Windows.Automation.AutomationElement]::FromHandle([IntPtr]$ready.hwnd)
    $main.SetFocus()
    Screenshot $main 'home-before'
    $homeNavigation = Find '游戏概览' $main
    Check 'compact navigation retains a usable icon button' ($homeNavigation.Current.BoundingRectangle.Width -ge 36 -and $homeNavigation.Current.BoundingRectangle.Width -le 56)
    Invoke (Find '折叠或展开导航' $main)
    Check 'expanded navigation exposes full-width rows' ((Find '游戏概览' $main).Current.BoundingRectangle.Width -ge 180)
    Screenshot $main 'home-expanded'
    Invoke (Find '折叠或展开导航' $main)
    $transform = [System.Windows.Automation.TransformPattern]$main.GetCurrentPattern([System.Windows.Automation.TransformPattern]::Pattern)
    $transform.Resize(980,620)
    Start-Sleep -Milliseconds 300
    $startSettings = Find '游戏设置' $main
    Check 'minimum window keeps launch settings in view' (-not $startSettings.Current.IsOffscreen -and $startSettings.Current.BoundingRectangle.Right -le $main.Current.BoundingRectangle.Right)
    Screenshot $main 'home-minimum'
    $transform.Resize(1280,800)
    Start-Sleep -Milliseconds 300
    $confirm = Find '确认切换游戏账号' $main
    Check 'account switch requires an explicit action' (-not $confirm.Current.IsEnabled)
    $accounts = Find '选择游戏账号' $main
    ([System.Windows.Automation.ExpandCollapsePattern]$accounts.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)).Expand()
    # DropDownOpened refreshes the bound collection; wait for its item peers to settle.
    Start-Sleep -Milliseconds 350
    $savedAccount = Find 'UIA 测试账号' $null
    $walker = [System.Windows.Automation.TreeWalker]::ControlViewWalker
    while ($savedAccount.Current.ControlType -ne [System.Windows.Automation.ControlType]::ListItem) { $savedAccount = $walker.GetParent($savedAccount) }
    ([System.Windows.Automation.SelectionItemPattern]$savedAccount.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)).Select()
    ([System.Windows.Automation.ExpandCollapsePattern]$accounts.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)).Collapse()
    Start-Sleep -Milliseconds 200
    Check 'selecting saved account only enables confirmation' ($confirm.Current.IsEnabled)
    Invoke (Find '游戏设置' $main)
    $close = Find '关闭游戏设置' $null
    $walker = [System.Windows.Automation.TreeWalker]::ControlViewWalker
    $dialog = $close
    while ($dialog.Current.ControlType -ne [System.Windows.Automation.ControlType]::Window) { $dialog = $walker.GetParent($dialog) }
    $tab = Find '启动参数' $dialog
    ([System.Windows.Automation.SelectionItemPattern]$tab.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)).Select()
    Start-Sleep -Milliseconds 350
    $width = Find '游戏分辨率宽度' $dialog
    $height = Find '游戏分辨率高度' $dialog
    SetValue $width '1920'; SetValue $height '1080'
    Check 'external UIA edits resolution' ((ReadValue $width) -eq '1920' -and (ReadValue $height) -eq '1080')
    SetValue $width '0'
    $feedback = Find 'StartupSettingsFeedback' $dialog
    Check 'invalid input has readable feedback' ($feedback.Current.Name.Contains('有效分辨率'))
    SetValue $width '1920'
    # Scroll the actual popup so the save action can be reached by a user.
    $scroll = $dialog.FindFirst([System.Windows.Automation.TreeScope]::Descendants,
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::IsScrollPatternAvailableProperty,$true)))
    if ($null -ne $scroll) {
        ([System.Windows.Automation.ScrollPattern]$scroll.GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern)).SetScrollPercent(-1,100)
    }
    Invoke (Find '保存启动设置' $dialog)
    Check 'save shows success through UI Automation' ((Find 'StartupSettingsFeedback' $dialog).Current.Name.Contains('已保存'))
    Screenshot $dialog 'startup-saved'
    Invoke $close
    Invoke (Find '游戏设置' $main)
    $close = Find '关闭游戏设置' $null
    $dialog = $close
    while ($dialog.Current.ControlType -ne [System.Windows.Automation.ControlType]::Window) { $dialog = $walker.GetParent($dialog) }
    ([System.Windows.Automation.SelectionItemPattern](Find '启动参数' $dialog).GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)).Select()
    Check 'external UIA reopen restores resolution' ((ReadValue (Find '游戏分辨率宽度' $dialog)) -eq '1920' -and (ReadValue (Find '游戏分辨率高度' $dialog)) -eq '1080')
    Invoke $close
    $games = Find '切换游戏' $main
    $items = $games.FindAll([System.Windows.Automation.TreeScope]::Children,
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty,[System.Windows.Automation.ControlType]::ListItem)))
    Check 'game selector exposes selectable controls' ($items.Count -ge 2)
    ([System.Windows.Automation.SelectionItemPattern]$items[1].GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)).Select()
    Start-Sleep -Milliseconds 350
    Invoke (Find '游戏设置' $main)
    $close = Find '关闭游戏设置' $null
    $dialog = $close
    while ($dialog.Current.ControlType -ne [System.Windows.Automation.ControlType]::Window) { $dialog = $walker.GetParent($dialog) }
    ([System.Windows.Automation.SelectionItemPattern](Find '启动参数' $dialog).GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)).Select()
    Check 'other game does not inherit changed resolution' ((ReadValue (Find '游戏分辨率宽度' $dialog)) -eq '1600' -and (ReadValue (Find '游戏分辨率高度' $dialog)) -eq '900')
    Screenshot $dialog 'other-game-settings'
    Invoke $close
    ([System.Windows.Automation.SelectionItemPattern]$items[0].GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)).Select()
    Invoke (Find '游戏设置' $main)
    $close = Find '关闭游戏设置' $null
    $dialog = $close
    while ($dialog.Current.ControlType -ne [System.Windows.Automation.ControlType]::Window) { $dialog = $walker.GetParent($dialog) }
    ([System.Windows.Automation.SelectionItemPattern](Find '启动参数' $dialog).GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)).Select()
    Check 'returning to original game restores its own resolution' ((ReadValue (Find '游戏分辨率宽度' $dialog)) -eq '1920')
    Invoke $close
    Invoke (Find '安装与设置' $main)
    Check 'installation navigation opens game settings' ($null -ne (Find '游戏安装目录' $main))
    Invoke (Find '抽卡与时长' $main)
    Check 'library opens from actual navigation button' ($null -ne (Find '抽卡档案卡池' $main))
    Screenshot $main 'library'
    Invoke (Find '功能与工具' $main)
    Screenshot $main 'tools'
    Check 'feature navigation is available' ($null -ne (Find '游戏概览' $main))
    Invoke (Find '游戏概览' $main)
    Check 'returning home restores start-settings entry' ($null -ne (Find '游戏设置' $main))
}
catch { $results.Add([pscustomobject]@{name='driver error';passed=$false;error=$_.Exception.ToString()}); throw }
finally {
    [IO.File]::WriteAllText((Join-Path $ReportDirectory 'desktop-interaction.json'), ($results | ConvertTo-Json -Depth 5), [Text.Encoding]::UTF8)
    [IO.File]::WriteAllText((Join-Path $ReportDirectory 'stop'), '')
    if (-not $process.HasExited) { $null = $process.WaitForExit(10000) }
}
