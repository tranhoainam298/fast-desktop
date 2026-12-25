param([Parameter(Mandatory)][string]$DemoTitle,[Parameter(Mandatory)][string]$StatePath)
$ErrorActionPreference='Stop'
if ($DemoTitle -notmatch '^FastDesktop_Manual_[0-9a-f]{32}$') { throw 'Use only the generated fixture title.' }
if ([IO.Path]::GetFileName($StatePath) -ne 'state.json' -or (Test-Path -LiteralPath $StatePath)) { throw 'Use only a fresh state path.' }
$dir=[IO.Path]::GetFullPath([IO.Path]::GetDirectoryName($StatePath))
if (-not ([IO.Path]::GetFileName($dir).StartsWith('fast-desktop-manual-'))) { throw 'Use the dedicated temporary folder.' }
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
[System.Windows.Forms.Application]::EnableVisualStyles()
$form=New-Object System.Windows.Forms.Form
$form.Text=$DemoTitle;$form.StartPosition='CenterScreen';$form.Size=New-Object Drawing.Size(630,360)
$form.FormBorderStyle='FixedDialog';$form.MaximizeBox=$false;$form.MinimizeBox=$true
$heading=New-Object Windows.Forms.Label
$heading.Text='FAST DESKTOP - OWNED QA FIXTURE';$heading.Location=New-Object Drawing.Point(20,20);$heading.AutoSize=$true
$label=New-Object Windows.Forms.Label
$label.Text='Please leave this test window active.';$label.Location=New-Object Drawing.Point(20,60);$label.AutoSize=$true
$btn=New-Object Windows.Forms.Button
$btn.Text='Run demo';$btn.AccessibleName='Run demo';$btn.Size=New-Object Drawing.Size(180,60);$btn.Location=New-Object Drawing.Point(20,100)
$edit=New-Object Windows.Forms.TextBox
$edit.Name='EditControl';$edit.Text='SYNTHETIC_EDIT_CANARY';$edit.AccessibleName='SYNTHETIC_EDIT_CANARY';$edit.Location=New-Object Drawing.Point(20,190);$edit.Width=320
$pw=New-Object Windows.Forms.TextBox
$pw.UseSystemPasswordChar=$true;$pw.Text='SYNTHETIC_PASSWORD_CANARY';$pw.AccessibleName='SYNTHETIC_PASSWORD_CANARY';$pw.Location=New-Object Drawing.Point(20,230);$pw.Width=320
$script:clicks=0
function Write-State {
  $data=@{title=$DemoTitle;pid=$PID;hwnd=$form.Handle.ToInt64();clicks=$script:clicks;ready=$true}
  $tmp=$StatePath+'.tmp'
  [IO.File]::WriteAllText($tmp,($data|ConvertTo-Json -Compress),[Text.UTF8Encoding]::new($false))
  if (Test-Path -LiteralPath $StatePath) {[IO.File]::Replace($tmp,$StatePath,[NullString]::Value)} else {[IO.File]::Move($tmp,$StatePath)}
}
$form.Add_Shown({$form.Activate();Write-State})
$btn.Add_Click({$script:clicks++;$btn.Enabled=$false;$label.Text='PASS: exactly one invocation';Write-State})
$form.Controls.AddRange(@($heading,$label,$btn,$edit,$pw))
$timer=New-Object Windows.Forms.Timer
$timer.Interval=100
$timer.Add_Tick({if(Test-Path -LiteralPath (Join-Path $dir 'minimize.signal')){$timer.Stop();$form.WindowState=[Windows.Forms.FormWindowState]::Minimized}})
$timer.Start()
try {[void]$form.ShowDialog()} finally {$timer.Dispose();$form.Dispose()}
