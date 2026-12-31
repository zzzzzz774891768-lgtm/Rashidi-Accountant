$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

# The repository files must live directly at the archive/repository root.
$rootRequired = @('.github/workflows/build-windows.yml','Rashidi.Accountant.Windows.sln','Rashidi.Accountant.Windows.csproj','App.xaml','App.xaml.cs','Views','Domain','Infrastructure','Installer')
foreach ($relative in $rootRequired) {
    if (!(Test-Path (Join-Path $root $relative))) { throw "Required root-level item is missing: $relative" }
}
if (!(Test-Path (Join-Path $root '.github/workflows/build-windows.yml'))) { throw 'GitHub workflow must be in the root .github directory.' }

$projectPath = Join-Path $root 'Rashidi.Accountant.Windows.csproj'
[xml]$proj = Get-Content -Raw $projectPath
$propertyGroups = @($proj.Project.PropertyGroup)
$tf = $propertyGroups | Where-Object { $_.TargetFrameworkVersion } | Select-Object -First 1
if ($tf.TargetFrameworkVersion -ne 'v4.8') { throw 'The project must target .NET Framework 4.8.' }
if ($tf.PlatformTarget -ne 'x86') { throw 'PlatformTarget must be x86.' }
if ($tf.LangVersion -ne '7.3') { throw 'LangVersion must be C# 7.3.' }
if ($tf.Prefer32Bit -ne 'false') { throw 'Prefer32Bit must be false for the explicit x86 target.' }

function Normalize-ProjectPath([string]$value) { return $value.Replace('\','/').TrimStart('./') }
$compiled = @($proj.Project.ItemGroup.Compile | ForEach-Object { Normalize-ProjectPath $_.Include })
$pages = @($proj.Project.ItemGroup.Page | ForEach-Object { Normalize-ProjectPath $_.Include })
$appDefs = @($proj.Project.ItemGroup.ApplicationDefinition | ForEach-Object { Normalize-ProjectPath $_.Include })
foreach ($path in $compiled) { if (!(Test-Path (Join-Path $root $path))) { throw "Compile Include references missing file: $path" } }
foreach ($path in $pages) { if (!(Test-Path (Join-Path $root $path))) { throw "Page Include references missing XAML: $path" } }
foreach ($path in $appDefs) { if (!(Test-Path (Join-Path $root $path))) { throw "ApplicationDefinition references missing XAML: $path" } }

$allCs = Get-ChildItem -Path $root -Recurse -Filter '*.cs' | Where-Object { $_.FullName -notmatch '[\\/](bin|obj|packages|artifacts|\.git)[\\/]' }
$allCs = $allCs | Where-Object { @('Services/DeviceToolsService.cs','Services/PhoneOutputTranslator.cs','Services/PhoneProgrammingService.cs','Views/PhoneProgrammingWindow.xaml.cs','Services/PhoneNetworkService.cs','Views/AppPickerWindow.cs','Views/ApnEditorWindow.cs','Views/PhoneProgrammingWindow.xaml') -notcontains $_.FullName.Substring($root.Length + 1).Replace('\','/') }
$allXaml = Get-ChildItem -Path $root -Recurse -Filter '*.xaml' | Where-Object { $_.FullName -notmatch '[\\/](bin|obj|packages|artifacts|\.git)[\\/]' }
$allXaml = $allXaml | Where-Object { @('Services/DeviceToolsService.cs','Services/PhoneOutputTranslator.cs','Services/PhoneProgrammingService.cs','Views/PhoneProgrammingWindow.xaml.cs','Services/PhoneNetworkService.cs','Views/AppPickerWindow.cs','Views/ApnEditorWindow.cs','Views/PhoneProgrammingWindow.xaml') -notcontains $_.FullName.Substring($root.Length + 1).Replace('\','/') }
foreach ($file in $allCs) {
    $rel = Normalize-ProjectPath ($file.FullName.Substring($root.Length + 1))
    if ($compiled -notcontains $rel) { throw "C# source is not registered in .csproj Compile: $rel" }
}
foreach ($file in $allXaml) {
    $rel = Normalize-ProjectPath ($file.FullName.Substring($root.Length + 1))
    if ($rel -ne 'App.xaml' -and $pages -notcontains $rel) { throw "XAML view is not registered in .csproj Page: $rel" }
    if ($rel -eq 'App.xaml' -and $appDefs -notcontains $rel) { throw 'App.xaml must be registered as ApplicationDefinition.' }
    [xml]$xaml = Get-Content -Raw $file.FullName
    foreach ($button in $xaml.SelectNodes("//*[local-name()='Button']")) {
        $click = $button.GetAttribute('Click')
        $command = $button.GetAttribute('Command')
        $enabled = $button.GetAttribute('IsEnabled')
        if ([string]::IsNullOrWhiteSpace($click) -and [string]::IsNullOrWhiteSpace($command) -and $enabled -ne 'False' -and $enabled -ne 'false') {
            throw "Active Button has no Click/Command and is not disabled in $rel"
        }
    }
    $className = $xaml.DocumentElement.GetAttribute('Class', 'http://schemas.microsoft.com/winfx/2006/xaml')
    if ($className) {
        $codePath = [System.IO.Path]::ChangeExtension($file.FullName, '.xaml.cs')
        if (!(Test-Path $codePath) -and $rel -ne 'App.xaml') { throw "Missing code-behind for $rel" }
        if (Test-Path $codePath) {
            $code = Get-Content -Raw $codePath
            foreach ($attr in @('Click','Loaded','Closing','PreviewKeyDown','SelectionChanged','TextChanged','MouseDoubleClick','KeyDown','PreviewKeyUp','KeyUp','Checked','Unchecked','LostFocus','GotFocus','PreviewTextInput','DropDownClosed','ContentRendered','PasswordChanged','ValueChanged','SelectedDateChanged')) {
                $events = @($xaml.SelectNodes("//*[@$attr]") | ForEach-Object { $_.GetAttribute($attr) } | Where-Object { $_ -match '^[A-Za-z_][A-Za-z0-9_]*$' } | Select-Object -Unique)
                foreach ($eventName in $events) { if ($code -notmatch ('\b' + [regex]::Escape($eventName) + '\s*\(')) { throw "XAML event handler '$eventName' not found in $codePath" } }
            }
        }
    }
}

# Validate all XML project/UI/install files.
$xmlFiles = @('App.xaml','App.config','Rashidi.Accountant.Windows.csproj','Installer/Rashidi-Accountant.iss','Views/AuthWindow.xaml','Views/MainWindow.xaml','Views/PinLockWindow.xaml','Views/JsonEditorWindow.xaml','Views/ProductEditorWindow.xaml','Views/InvoiceEditorWindow.xaml','Views/AccountDetailWindow.xaml')
foreach ($relative in $xmlFiles) {
    $path = Join-Path $root $relative
    if (!(Test-Path $path)) { throw "Missing required XML/source file: $relative" }
    if ($relative -notlike '*.iss') { try { [xml](Get-Content -Raw $path) | Out-Null } catch { throw "Invalid XML in $relative : $_" } }
}

# Verify the Firebase client configuration is the same project as the Android reference.
$firebasePath = Join-Path $root 'Configuration/firebase.json'
$googlePath = Join-Path $root 'Configuration/source-google-services.json'
try { $firebase = Get-Content -Raw $firebasePath | ConvertFrom-Json } catch { throw "Invalid Firebase JSON: $_" }
try { $google = Get-Content -Raw $googlePath | ConvertFrom-Json } catch { throw "Invalid bundled Google Services JSON: $_" }
if ([string]::IsNullOrWhiteSpace($firebase.databaseUrl) -or $firebase.projectId -ne 'accountant-al-rashidi') { throw 'Firebase project coordinates do not match the inspected Android project.' }
if ($google.project_info.project_id -ne $firebase.projectId -or $google.project_info.firebase_url.TrimEnd('/') -ne $firebase.databaseUrl.TrimEnd('/')) { throw 'Bundled Google Services project coordinates do not match firebase.json.' }
if ([string]::IsNullOrWhiteSpace($google.client[0].api_key[0].current_key)) { throw 'Bundled Google Services file has no Firebase client key.' }
$projectText = Get-Content -Raw (Join-Path $root 'Rashidi.Accountant.Windows.csproj')
if ($projectText -notmatch 'Configuration\\source-google-services\.json' -or $projectText -notmatch 'CopyToOutputDirectory>PreserveNewest') { throw 'Firebase Google Services client config must be copied beside the executable.' }
$firebaseConfig = Get-Content (Join-Path $root 'Infrastructure/FirebaseConfig.cs') -Raw
if ($firebaseConfig -notmatch 'RASHIDI_FIREBASE_API_KEY' -or $firebaseConfig -notmatch 'firebase\.local\.json' -or $firebaseConfig -notmatch 'source-google-services\.json') { throw 'Firebase runtime key resolution must support bundled, environment and local sources.' }

$paths = Get-Content (Join-Path $root 'Infrastructure/FirebasePaths.cs') -Raw
foreach ($name in @('rashidi_cloud_','rashidi_user_directory','invitation_codes','rashidi_deleted_rooms_guard','deleted_items','kicked_devices','accounts','products','warehouses','invoices','transactions','stockMovements','stockAdjustments','dailyJournalEntries','dailyRepaymentSchedules','dailyClosings','serviceOrders','printingCopyRecordsV31','quotations','auditLogs','users','devices')) {
    if ($paths -notmatch [regex]::Escape($name)) { throw "Firebase path/collection missing from FirebasePaths.cs: $name" }
}
$session = Get-Content (Join-Path $root 'Services/SessionService.cs') -Raw
foreach ($name in @('invitationCodeUsed','used_by_uid','is_used','GetWithEtagAsync','PutIfMatchAsync','ReleaseInvitationClaimAsync','DeleteCurrentUserAsync')) { if ($session -notmatch [regex]::Escape($name)) { throw "Invitation registration invariant missing: $name" } }
$app = Get-Content (Join-Path $root 'App.xaml.cs') -Raw
$securityProtocolMatch = [regex]::Match($app, 'SecurityProtocol\s*\|?=')
if (-not $securityProtocolMatch.Success -or $securityProtocolMatch.Index -gt $app.IndexOf('base.OnStartup')) { throw 'TLS 1.2/1.1/1.0 must be enabled before base.OnStartup and Firebase initialization.' }
$invoice = Get-Content (Join-Path $root 'Domain/InvoicePostingEngine.cs') -Raw
foreach ($name in @('ACC-REV-SALES','ACC-REV-RET','ACC-LIAB-TAX','ACC-COST-COGS','ACC-ASSET-INV','stockMovements','sale_return','purchase','MOV-RET-','MOV-INV-','EnsureNoLaterActivity')) { if ($invoice -notmatch [regex]::Escape($name)) { throw "Invoice posting parity token missing: $name" } }
$localStore = Get-Content (Join-Path $root 'Infrastructure/LocalStore.cs') -Raw
foreach ($name in @('room_wipe_epoch','roomWipeEpoch','RoomWipeEpoch','ApplyBatch','sync_outbox')) { if ($localStore -notmatch [regex]::Escape($name)) { throw "Local persistence/outbox invariant missing: $name" } }
$sync = Get-Content (Join-Path $root 'Services/CloudSyncService.cs') -Raw
if ($sync.IndexOf('CheckRemoteRevocationAsync(session, token)') -gt $sync.IndexOf('PushPendingAsync(session, token)')) { throw 'Revocation check must precede outbox upload.' }
$workflow = Get-Content (Join-Path $root '.github/workflows/build-windows.yml') -Raw
foreach ($required in @('main','master','workflow_dispatch','tags:','contents: write','retention-days: 1','gh release create','gh release upload','Rashidi-Accountant-Setup-x86.exe','Rashidi-Accountant-Portable-x86.zip')) { if ($workflow -notmatch [regex]::Escape($required)) { throw "Workflow requirement missing: $required" } }
if ($workflow.Contains('continue-on-error: true') -or $workflow.Contains('Auto Unzip Phone Update') -or $workflow.Contains("Get-ChildItem -Filter '*.zip'")) { throw 'Required CI checks cannot be ignored and CI must not select/delete arbitrary ZIP files.' }
if (-not $workflow.Contains("Get-ChildItem -Path ./Scripts -Filter 'verify-*.py' -File") -or -not $workflow.Contains('$failed.Count -gt 0') -or -not $workflow.Contains('throw ("Source verification failed: ') -or $workflow.Contains('Informational verifier') -or $workflow.Contains('$global:LASTEXITCODE = 0')) { throw 'Every source verifier must run as a required CI check; CI must not mask non-zero exits.' }
if ((Get-Content (Join-Path $root 'Properties/AssemblyInfo.cs') -Raw) -notmatch 'AssemblyVersion\(\"1\.3\.82\.0\"\)' -or (Get-Content (Join-Path $root 'Installer/Rashidi-Accountant.iss') -Raw) -notmatch '#define AppVersion \"1\.3\.82\"') { throw 'Windows Assembly and installer versions must both be 1.3.82.' }

# Regression checks for the exact SQLite, namespace, numeric, connectivity and local-mode fixes.
$projectText = Get-Content (Join-Path $root 'Rashidi.Accountant.Windows.csproj') -Raw
foreach ($path in @('packages\Stub.System.Data.SQLite.Core.NetFramework.1.0.119.0\lib\net46\System.Data.SQLite.dll','packages\Stub.System.Data.SQLite.Core.NetFramework.1.0.119.0\build\net46\x86\SQLite.Interop.dll')) {
    if ($projectText -notmatch [regex]::Escape($path)) { throw "SQLite path regression: $path" }
}
$localStoreText = Get-Content (Join-Path $root 'Infrastructure/LocalStore.cs') -Raw
if ($localStoreText -notmatch 'using System.Linq;') { throw 'LocalStore.cs must import System.Linq.' }
foreach ($file in @('Views/PartyVoucherWindow.xaml.cs','Services/CloudSyncService.cs')) {
    if ((Get-Content (Join-Path $root $file) -Raw) -notmatch 'using Rashidi\.Accountant\.Windows\.Domain;') { throw "$file must import the Domain namespace." }
}
$restText = Get-Content (Join-Path $root 'Infrastructure/FirebaseRestClient.cs') -Raw
if ($restText -notmatch 'TimeSpan\.FromSeconds\(120\)' -or $restText -notmatch 'GetBaseException') { throw 'Firebase HTTP timeout/probe error propagation regression.' }
$deviceText = Get-Content (Join-Path $root 'Services/SessionService.cs') -Raw
if ($deviceText -notmatch 'MachineGuid' -or $deviceText -notmatch 'SHA256\.Create' -or $deviceText -notmatch 'Environment\.MachineName' -or $deviceText -notmatch '"MACHINEGUID\|" \+ machineGuid\.Trim\(\)\.ToUpperInvariant\(\)') { throw 'Device ID must be a SHA-256 fingerprint of MachineGuid and computer name.' }
foreach ($token in @('EnsureDeviceAuthorizationAsync','IsSubUserAccessDenied','dir["cloudRoomId"]')) { if ($deviceText -notmatch [regex]::Escape($token)) { throw "Android directory/device security parity missing: $token" } }
$authXaml = Get-Content (Join-Path $root 'Views/AuthWindow.xaml') -Raw
$authCode = Get-Content (Join-Path $root 'Views/AuthWindow.xaml.cs') -Raw
foreach ($handler in @('LocalMode_Click','GmailSuffix_Click')) { if ($authXaml -notmatch $handler -or $authCode -notmatch ($handler + '\s*\(')) { throw "AuthWindow handler missing: $handler" } }
if ($authCode -notmatch 'SaveProtectedSession\(null\)') { throw 'Local mode must clear a previous cached cloud session to allow explicit account switching.' }
$mainCode = Get-Content (Join-Path $root 'Views/MainWindow.xaml.cs') -Raw
if ($mainCode -notmatch '_session\.IsLocal \|\| _sessions == null') { throw 'Local mode must reject cloud-only device management calls.' }
if ($mainCode -notmatch '_syncHadWarning' -or $mainCode -notmatch 'syncErrorBanner\.Visibility = Visibility\.Visible') { throw 'Optional collection sync warnings must stay visible in the top sync banner.' }
if ($mainCode -notmatch 'NormalizeInvoiceKind\(JObject invoice\)' -or $mainCode -notmatch 'NormalizeInvoiceKind\(o\)') { throw 'Invoice list must normalize Android/Windows kind and type values before filtering.' }
$accountsViewCode = Get-Content (Join-Path $root 'Views/Pages/AccountsView.xaml.cs') -Raw
if ($accountsViewCode -notmatch 'AccountOpenRequested\?\.Invoke\(account\)' -or $accountsViewCode -notmatch 'DispatcherPriority\.Background') { throw 'Account row click must defer ledger navigation until the DataGrid selection event completes.' }
$invoiceViewCode = Get-Content (Join-Path $root 'Views/Pages/InvoicesView.xaml.cs') -Raw
if ($invoiceViewCode -notmatch 'gridRecords\.ItemsSource = _invoiceRows' -or $invoiceViewCode -notmatch 'gridRecords\.Items\.Refresh\(\)') { throw 'Invoice DataGrid must refresh its dedicated row source after save/filter/sync.' }
$productViewCode = Get-Content (Join-Path $root 'Views/Pages/ProductsView.xaml.cs') -Raw
if ($productViewCode -notmatch 'btnDeleteProduct\.IsEnabled = selected') { throw 'Product delete action must follow current selection state.' }
if ($localStoreText -notmatch 'PRAGMA busy_timeout=60000' -or $localStoreText -notmatch 'currentJournalMode' -or $localStoreText -notmatch 'DatabaseLocks\.GetOrAdd') { throw 'SQLite lock prevention requires long busy timeout, per-file process lock, and one-time WAL initialization.' }
if ($workflow -notmatch 'verify-stage7-data-ui\.py') { throw 'GitHub Actions must run stage 7 account/invoice/SQLite regressions before build.' }
$syncText = Get-Content (Join-Path $root 'Services/CloudSyncService.cs') -Raw
if ($syncText -notmatch 'coreCollections' -or $syncText -notmatch 'SyncWarning\?\.Invoke' -or $syncText -notmatch 'continue;') { throw 'Optional pull failures must not block required Firebase collections.' }
$mainXaml = Get-Content (Join-Path $root 'Views/MainWindow.xaml') -Raw
foreach ($token in @('WindowState="Maximized"','MinWidth="1024"','MinHeight="680"','x:Name="syncErrorBanner"','x:Name="txtSyncError"','x:Name="btnSyncNow"')) { if ($mainXaml -notmatch [regex]::Escape($token)) { throw "MainWindow regression: $token" } }
$appCode = Get-Content (Join-Path $root 'App.xaml.cs') -Raw
foreach ($handler in @('DispatcherUnhandledException','AppDomain.CurrentDomain.UnhandledException','TaskScheduler.UnobservedTaskException')) { if ($appCode -notmatch [regex]::Escape($handler)) { throw "Global exception handling missing: $handler" } }
$invoiceEditor = Get-Content (Join-Path $root 'Views/InvoiceEditorWindow.xaml.cs') -Raw
foreach ($token in @('!IsLoaded','_initializing','ACC-CASH-MAIN','ACC-CUST-CASH','WH-MAIN')) { if ($invoiceEditor -notmatch [regex]::Escape($token)) { throw "Invoice editor startup guard/default missing: $token" } }
$workspaceCode = Get-Content (Join-Path $root 'Services/AccountingWorkspaceService.cs') -Raw
foreach ($token in @('EnsureDefaultStructures','ACC-CASH-MAIN','ACC-CUST-CASH','WH-MAIN')) { if ($workspaceCode -notmatch [regex]::Escape($token)) { throw "Local/new-room structure setup missing: $token" } }
foreach ($token in @('btnTabDashboard','btnTabAccounts','btnTabInvoices','btnTabStatistics','btnTabOperations','drawerLayer','SyncRetry_Click','invoiceSubTabs','StatisticsPanel')) { if ($mainXaml -notmatch [regex]::Escape($token)) { throw "Desktop navigation/sync shell missing: $token" } }
foreach ($token in @('notificationsV16','auditLogs','dailyRepaymentSchedules','printingCopyRecordsV31','serviceOrders')) { if ($syncText -notmatch [regex]::Escape($token)) { throw "Optional pull collection missing: $token" } }

$workspaceText = Get-Content (Join-Path $root 'Services/AccountingWorkspaceService.cs') -Raw
if ($workspaceText -notmatch 'defaultWarehouse' -or $workspaceText -notmatch 'SaveAccountWithOpeningTransaction') { throw 'CS0136/default warehouse or atomic opening journal regression.' }
$accountDetailText = Get-Content (Join-Path $root 'Views/AccountDetailWindow.xaml.cs') -Raw
$previewText = Get-Content (Join-Path $root 'Views/PdfDocumentPreviewWindow.cs') -Raw
foreach ($token in @('ComputeSignedLineDelta','PartyVoucherWindow','ShowLedgerDocumentPreview','wa.me')) { if ($accountDetailText -notmatch [regex]::Escape($token)) { throw "Account statement action missing: $token" } }
if ($previewText -notmatch 'PrintDocument' -or $accountDetailText -notmatch 'ShowPreview') { throw 'Account statement must use preview-before-print.' }
$accountEditorText = Get-Content (Join-Path $root 'Views/AccountEditorWindow.xaml.cs') -Raw
foreach ($token in @('ACC-CAP-RETAINED','SaveAccountWithOpeningTransaction','txtCreditLimit','txtDueDays')) { if ($accountEditorText -notmatch [regex]::Escape($token)) { throw "Account opening/editor field missing: $token" } }
$mainXamlText = Get-Content (Join-Path $root 'Views/MainWindow.xaml') -Raw
$navItems = @(
    [pscustomobject]@{ Name = 'btnTabDashboard'; Label = 'الرئيسية' },
    [pscustomobject]@{ Name = 'btnTabAccounts'; Label = 'الحسابات' },
    [pscustomobject]@{ Name = 'btnTabInvoices'; Label = 'الفواتير' },
    [pscustomobject]@{ Name = 'btnTabStatistics'; Label = 'الإحصائيات' },
    [pscustomobject]@{ Name = 'btnTabOperations'; Label = 'اليومية' }
)
foreach ($entry in $navItems) {
    if ($mainXamlText -notmatch ('x:Name="' + [regex]::Escape($entry.Name) + '"') -or $mainXamlText -notmatch [regex]::Escape($entry.Label)) { throw "Android five-tab navigation item missing: $($entry.Name)" }
}
if ($mainXamlText -match '[\uD800-\uDBFF][\uDC00-\uDFFF]' -or $mainXamlText -match '[\u2600-\u27BF]') { throw 'Main navigation must use Windows 7-compatible text/symbols without emoji.' }
$dashboardStart = $mainXamlText.IndexOf('<Grid x:Name="DashboardPanel"')
$statsStart = $mainXamlText.IndexOf('<Grid x:Name="StatisticsPanel"')
if ($dashboardStart -lt 0 -or $statsStart -lt $dashboardStart) { throw 'Dashboard and separate daily StatisticsPanel are required.' }
$dashboardMarkup = $mainXamlText.Substring($dashboardStart, $statsStart - $dashboardStart)
if ($dashboardMarkup.Contains('metricsList') -or $dashboardMarkup.Contains('txtSmartRecap')) { throw 'Dashboard must not contain KPI cards or smart-recap totals.' }
$invoiceEditorText = Get-Content (Join-Path $root 'Views/InvoiceEditorWindow.xaml.cs') -Raw
if ($invoiceEditorText -notmatch '!IsLoaded\s*\|\|\s*_initializing') { throw 'Invoice ComboBox selection guards must ignore early initialization events.' }

$manualJournalXaml = Get-Content (Join-Path $root 'Views/ManualJournalWindow.xaml') -Raw
$manualJournalCode = Get-Content (Join-Path $root 'Views/ManualJournalWindow.xaml.cs') -Raw
foreach ($token in @('ValidateJournalLinesBalanced','SaveTransaction','manual_journal')) { if ($manualJournalCode -notmatch [regex]::Escape($token)) { throw "Manual journal validation/persistence missing: $token" } }
$accountDetailXaml = Get-Content (Join-Path $root 'Views/AccountDetailWindow.xaml') -Raw
if ($manualJournalXaml -notmatch 'Click="Save_Click"' -or ($accountDetailXaml -match 'btnManualJournal' -and $accountDetailXaml -notmatch 'x:Name="btnManualJournal"[^>]*Visibility="Collapsed"')) { throw 'Manual journal remains available in its dedicated editor and is collapsed in the crowded account-detail toolbar.' }
if ($accountDetailXaml -notmatch 'x:Name="dpFromDate"' -or $accountDetailXaml -notmatch 'x:Name="dpToDate"' -or $accountDetailXaml -notmatch 'SelectedDateChanged="DateFilter_Changed"') { throw 'Account statement must use immediate DatePicker filtering rather than manual date textboxes.' }
$sessionCode = Get-Content (Join-Path $root 'Services/SessionService.cs') -Raw
$localStoreCode = Get-Content (Join-Path $root 'Infrastructure/LocalStore.cs') -Raw
if ($sessionCode -notmatch 'GetSavedAccounts' -or $sessionCode -notmatch 'RestoreSavedAccountAsync' -or $sessionCode -notmatch 'PersistSession' -or $localStoreCode -notmatch 'SaveProtectedAccountSession' -or $localStoreCode -notmatch 'ProtectedData.Protect') { throw 'Encrypted saved-account switching must be implemented in SessionService and LocalStore.' }
if ($sessionCode -notmatch 'ForLocalStore' -or $localStoreCode -notmatch 'session-' -or $localStoreCode -notmatch 'saved-accounts.dpapi') { throw 'Each user/room must have an isolated protected session file and a shared encrypted saved-account index.' }
if ($mainCode -notmatch 'SwitchToSavedAccount_Click' -or $mainCode -notmatch [regex]::Escape('new LocalStore("room-"')) { throw 'MainWindow must switch to a saved account using its separate room/user database scope.' } 
$accountEditorCode = Get-Content (Join-Path $root 'Views/AccountEditorWindow.xaml.cs') -Raw
foreach ($token in @('LoadExisting','PartyTransactionEngine.Build','SaveAccountWithOpeningTransaction','_workspace.SaveAccountAsync(Account)')) { if ($accountEditorCode -notmatch [regex]::Escape($token)) { throw "Structured account create/edit workflow missing: $token" } }
$accountsXamlPath = Join-Path $root 'Views/Pages/AccountsView.xaml'
$accountsCodePath = Join-Path $root 'Views/Pages/AccountsView.xaml.cs'
if (!(Test-Path $accountsXamlPath) -or !(Test-Path $accountsCodePath)) { throw 'AccountsView XAML and code-behind must both exist.' }
$accountsXaml = Get-Content $accountsXamlPath -Raw
$accountsCodeBehind = Get-Content $accountsCodePath -Raw
$accountsSource = $accountsXaml + "`n" + $accountsCodeBehind
if ($accountsSource -notmatch 'capital_drawings' -or $accountsSource -notmatch 'رأس المال والسحوبات') { throw 'Capital and drawings must be verified across AccountsView.xaml and AccountsView.xaml.cs.' }
if ($accountsXamlPath -notmatch 'AccountsView\.xaml$' -or $accountsCodePath -notmatch 'AccountsView\.xaml\.cs$') { throw 'Both AccountsView XAML and code-behind must be explicitly included in the account verifier.' }
if ($mainXaml -match 'cmbTypeFilter|كل الأنواع|للعرض فقط') { throw 'The generic all-types filter/read-only menu labels must not be present.' }
$productEditorXaml = Get-Content (Join-Path $root 'Views/ProductEditorWindow.xaml') -Raw
$productEditorCode = Get-Content (Join-Path $root 'Views/ProductEditorWindow.xaml.cs') -Raw
$workspaceText = Get-Content (Join-Path $root 'Services/AccountingWorkspaceService.cs') -Raw
if ($productEditorXaml -notmatch 'txtQuantity' -or $productEditorXaml -notmatch 'cmbWarehouse' -or $workspaceText -notmatch 'StockAdjustmentEngine\.Build') { throw 'Product create/edit must include warehouse quantity and stock adjustment posting in AccountingWorkspaceService.' }
if ($workspaceText.Contains('Formatting.None') -and -not $workspaceText.Contains('Newtonsoft.Json.Formatting.None') -and $workspaceText -notmatch 'using Newtonsoft\.Json;') { throw 'AccountingWorkspaceService must fully qualify Newtonsoft.Json.Formatting.None or import Newtonsoft.Json.' }
foreach ($path in @('<OutputPath>bin\Debug\x86\</OutputPath>','<OutputPath>bin\Release\x86\</OutputPath>','<Link>x86\SQLite.Interop.dll</Link>','CopySQLiteInteropToX86Output')) { if ($projectText -notmatch [regex]::Escape($path)) { throw "x86 output/native SQLite copy missing: $path" } }
$workflowText = Get-Content (Join-Path $root '.github/workflows/build-windows.yml') -Raw
$installerText = Get-Content (Join-Path $root 'Installer/Rashidi-Accountant.iss') -Raw
if (-not $workflowText.Contains('.\bin\Release\x86\Rashidi.Accountant.Windows.exe') -or -not $workflowText.Contains('.\bin\Release\x86\*') -or -not $installerText.Contains('..\bin\Release\x86\*')) { throw 'Build, portable ZIP and installer must all use the bin\Release\x86 output directory.' }
if ($workflowText.Contains('.\bin\Release\Rashidi.Accountant.Windows.exe') -or $installerText.Contains('..\bin\Release\*')) { throw 'Legacy non-x86 output paths must not be used in build or installer scripts.' }
$stage8Verifier = Join-Path $root 'Scripts/verify-stage8-home-journal-pdf.py'
if (!(Test-Path $stage8Verifier) -or $workflowText -notmatch 'verify-stage8-home-journal-pdf\.py') { throw 'Stage 8 home/journal/account PDF regression verifier must exist and run before build.' }
if ($mainCode -notmatch 'SafeFireAndForget') { throw 'Fire-and-forget UI tasks must have a safe exception sink.' }
$accountsCodeBehind = Get-Content (Join-Path $root 'Views/Pages/AccountsView.xaml.cs') -Raw
if ($accountsXaml -notmatch 'Click="OpenRow_Click"' -or $accountsXaml -notmatch 'PreviewKeyDown="GridRecords_PreviewKeyDown"' -or $accountsCodeBehind -notmatch 'AccountOpenRequested' -or $mainCode -notmatch 'accounts.AccountOpenRequested' -or $mainCode -notmatch 'OpenAccountRow') { throw 'Each account row must open its ledger by row button, Enter, or double-click through MainWindow.' }
if ($mainCode -notmatch '_section == "accounts"' -or $mainCode -notmatch 'DataGrid_DoubleClick') { throw 'Double-click on an account row must route to AccountDetailWindow rather than the generic editor.' }
$productViewXamlText = Get-Content (Join-Path $root 'Views/Pages/ProductsView.xaml') -Raw
$productViewCodeText = Get-Content (Join-Path $root 'Views/Pages/ProductsView.xaml.cs') -Raw
if ($productViewXamlText -notmatch 'btnArchiveSelected' -or $productViewXamlText -notmatch 'Click="Archive_Click"' -or $productViewCodeText -notmatch 'ArchiveProductRequested' -or $mainCode -notmatch 'ArchiveSelectedProduct(?:Async)?\(' -or $workspaceText -notmatch 'LocalMutation.Upsert\("products"') { throw 'Product deletion/archive must be wired from the UI through the synchronized workspace tombstone path.' }
if ($workspaceText -notmatch 'product\["isDeleted"\] = true' -or $workspaceText -notmatch 'product\["isArchived"\] = false' -or $workspaceText -notmatch 'product.Remove\("deletedAt"\)') { throw 'Product delete/archive/restore flags must be mutually exclusive and timestamps reset on restore.' }

# Independent page-host architecture: MainWindow has no shared named DataGrid.
if ($mainXaml -notmatch 'x:Name="PageHost"' -or $mainXaml -notmatch '<ContentControl') { throw 'MainWindow must host dedicated section pages using ContentControl.' }
if ($mainXaml -match '<DataGrid[^>]*x:Name="dataGrid"') { throw 'The former shared generic MainWindow DataGrid is forbidden.' }
$pinXaml = Get-Content (Join-Path $root 'Views/PinLockWindow.xaml') -Raw
$pinCode = Get-Content (Join-Path $root 'Views/PinLockWindow.xaml.cs') -Raw
foreach ($token in @('SHA256.Create()','security.pin.failed','security.pin.locked_until','failed >= 5','TimeSpan.FromSeconds(1)','changePin')) { if ($pinCode -notmatch [regex]::Escape($token)) { throw "PIN lock/change/lockout implementation missing: $token" } }
foreach ($token in @('txtCurrentPin','txtConfirmPin','PreviewKeyDown="Window_PreviewKeyDown"')) { if ($pinXaml -notmatch [regex]::Escape($token)) { throw "PIN window control/event missing: $token" } }
foreach ($page in @('DashboardView','AccountsView','InvoicesView','ProductsView','StockAdjustmentView','JournalView','StatisticsView','ReportsView','SettingsView','ServiceOrdersView','PrintingCopyingView','AIHubView','StatusView')) { if (!(Test-Path (Join-Path $root ("Views/Pages/" + $page + '.xaml')))) { throw "Independent WPF page missing: $page" } }
$reportsPage = Get-Content (Join-Path $root 'Views/Pages/ReportsView.xaml') -Raw
$settingsPage = Get-Content (Join-Path $root 'Views/Pages/SettingsView.xaml') -Raw
if (([regex]::Matches($reportsPage,'Tag="(?:capital_net_rep|profit_loss|sales_rep|purchases_rep|customers|suppliers|warehouse_statement_rep|products_perf|sales_by_product_rep|purchases_by_product_rep|low_stock|cashboxes_banks_rep|expenses_rep|daily_journal_rep|cashflow_rep|debt_aging|daily_summary_rep|balance_sheet)"')).Count -ne 18) { throw 'ReportsView must expose all 18 report keys.' }
if (([regex]::Matches($settingsPage,'Tag="(?:account_profile|personal|language|categories_and_services|daily_closing_settings|printing|notifications|whatsapp|ai_assistant|security|users|devices|archive|system|smart_recap|developer)"')).Count -ne 16) { throw 'SettingsView must expose all 16 settings sections.' }
$authCodeText = Get-Content (Join-Path $root 'Views/AuthWindow.xaml.cs') -Raw
foreach ($token in @('PinLockWindow.IsPinEnabled','new PinLockWindow(roomLocal)','new PinLockWindow(localStore)')) { if ($authCodeText -notmatch [regex]::Escape($token)) { throw "PIN must be checked on cloud/local startup: $token" } }
if ($mainCode -notmatch 'ChangePin_Click' -or $mainCode -notmatch 'ui.darkTheme') { throw 'Theme persistence and PIN change handlers are required.' }

# Independent phone-programming screen and cancellable tool execution.
if (Test-Path (Join-Path $root 'Services/PhoneProgrammingService.cs.enabled')) {
$phoneService = Get-Content (Join-Path $root 'Services/PhoneProgrammingService.cs') -Raw
$phoneWindowXaml = Get-Content (Join-Path $root 'Views/PhoneProgrammingWindow.xaml') -Raw
$phoneWindowCode = Get-Content (Join-Path $root 'Views/PhoneProgrammingWindow.xaml.cs') -Raw
if ($pages -notcontains 'Views/PhoneProgrammingWindow.xaml') { throw 'PhoneProgrammingWindow.xaml is not explicitly registered as a WPF Page.' }
foreach ($required in @('Views/PhoneProgrammingWindow.xaml.cs','Services/PhoneProgrammingService.cs')) {
    if ($compiled -notcontains (Normalize-ProjectPath $required)) { throw "Phone programming C# file is not explicitly registered: $required" }
}
foreach ($token in @('BeginOutputReadLine','BeginErrorReadLine','WaitForExit(150)','CancellationToken','token.IsCancellationRequested','process.Kill()','CreateNoWindow = true','UseShellExecute = false','Math.Max(1000, timeout)','FormatFastbootAsync','ReadFastbootDetailsAsync','ConfigureApnAsync','content insert --uri content://telephony/carriers','android.intent.action.INSERT','ParseOperatorNumeric','BackupAndroidAsync','RestoreAndroidAsync','LaunchScrcpyAsync','ReadIosInfoAsync','ReadIosDiagnosticsAsync','BackupIosAsync','LaunchHeimdallAsync','LaunchPhotoRecAsync')) {
    if ($phoneService -notmatch [regex]::Escape($token)) { throw "Phone programming service invariant missing: $token" }
}
foreach ($token in @('MessageBox.Show(this, firstText','هل أنت متأكد من المتابعة الآن؟','RunConfirmedAsync','CancelOperation_Click','CreateTicket_Click')) {
    if ($phoneWindowCode -notmatch [regex]::Escape($token)) { throw "Phone programming confirmation/cancel workflow missing: $token" }
}
foreach ($token in @('Click="ReadAndroid_Click"','Click="ApplyApn_Click"','cmbApnProfile','Click="FastbootFormat_Click"','Click="BackupAndroid_Click"','Click="RestoreAndroid_Click"','Click="InstallApk_Click"','Click="UninstallPackage_Click"','Click="Sideload_Click"','Click="LaunchScrcpy_Click"','Click="ReadIos_Click"','Click="LaunchHeimdall_Click"','Click="LaunchPhotoRec_Click"')) {
    if ($phoneWindowXaml -notmatch [regex]::Escape($token)) { throw "Phone programming XAML action missing: $token" }
}
if ($phoneWindowXaml -notmatch [regex]::Escape('BasedOn="{StaticResource AppButtonStyle}"') -or $phoneWindowXaml -notmatch [regex]::Escape('BasedOn="{StaticResource AppTextBoxStyle}"')) { throw 'Phone programming controls must inherit the shared application styles.' }
$phoneWorkflow = Get-Content (Join-Path $root '.github/workflows/build-windows.yml') -Raw
foreach ($token in @('scrcpy-win32-v1.17.zip','api.github.com/repos/jrjr/libimobiledevice-windows/releases/latest','heimdall-suite-1.4.0-win32.zip','Get-PeMachine $exe.FullName','0x014c','Optional scrcpy','Optional libimobiledevice','Optional Heimdall')) {
    if ($phoneWorkflow -notmatch [regex]::Escape($token)) { throw "Optional x86 phone-tool CI staging invariant missing: $token" }
}
if ($phoneWorkflow -notmatch [regex]::Escape('Get-ChildItem -Path $extract -Force | Copy-Item -Destination (Join-Path $toolsRoot ''Heimdall'') -Recurse -Force')) { throw 'Heimdall package must stage all adjacent runtime and driver files.' }
}

Write-Host "Static source verification passed: $($allCs.Count) C# files, $($allXaml.Count) XAML files, explicit .csproj coverage, XAML handlers, Firebase configuration and workflow checked." -ForegroundColor Green
Write-Host 'This verifies source registration/structure only; it does not replace MSBuild, Windows runtime, Firebase rules and accounting acceptance tests.' -ForegroundColor Yellow

$workspaceSnapshotText = Get-Content (Join-Path $root 'Services/AccountingWorkspaceService.cs') -Raw
if ($workspaceSnapshotText -notmatch 'ReadWorkspaceSnapshot' -or $workspaceSnapshotText -notmatch 'ReadWorkspaceSnapshot\(\"accounts\", \"products\", \"warehouses\", \"invoices\", \"stockMovements\"\)') { throw 'Invoice posting must load Store and related collections from one local snapshot.' }
