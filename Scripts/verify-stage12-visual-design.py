#!/usr/bin/env python3
"""Static acceptance checks for the Stage 12 WPF visual system and scroll behavior.
This validates XML/resource wiring and layout invariants; it does not replace MSBuild/WPF runtime testing.
"""
from pathlib import Path
import re
import sys
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
X_NS = '{http://schemas.microsoft.com/winfx/2006/xaml}'
PASS = 0
FAIL = 0


def check(label, condition):
    global PASS, FAIL
    if condition:
        PASS += 1
        print('PASS:', label)
    else:
        FAIL += 1
        print('FAIL:', label)


def read(rel):
    return (ROOT / rel).read_text(encoding='utf-8-sig')


def local_name(element):
    return element.tag.split('}')[-1]

# Application resources and key styles.
app_text = read('App.xaml')
try:
    app_root = ET.fromstring(app_text)
    app_xml_ok = True
except Exception as exc:
    app_root = None
    app_xml_ok = False
    print('XAML ERROR: App.xaml:', exc)
check('Application resource dictionary parses as valid XML', app_xml_ok)
app_keys = set()
if app_root is not None:
    app_keys = {e.attrib.get(X_NS + 'Key') for e in app_root.iter() if e.attrib.get(X_NS + 'Key')}
for key in [
    'AppBackgroundBrush', 'AppSurfaceBrush', 'AppPrimaryBrush', 'AppAccentBrush',
    'AppTextBrush', 'AppMutedBrush', 'AppBorderBrush', 'AppFocusBrush',
    'AppButtonStyle', 'AppTextBoxStyle', 'AppComboBoxStyle', 'AppPasswordBoxStyle',
    'AppDatePickerStyle', 'AppCheckBoxStyle', 'AppRadioButtonStyle', 'AppDataGridStyle',
    'AppDataGridCellStyle', 'AppDataGridHeaderStyle', 'AppDataGridRowStyle',
    'AppListViewStyle', 'AppListViewItemStyle'
]:
    check('Shared visual resource exists: ' + key, key in app_keys)
for tag in ['Window', 'UserControl', 'TextBlock', 'Button', 'TextBox', 'ComboBox', 'PasswordBox', 'DatePicker', 'CheckBox', 'RadioButton', 'DataGrid', 'DataGridCell', 'DataGridColumnHeader', 'DataGridRow', 'ListView', 'ListViewItem', 'ScrollViewer']:
    found = any(local_name(e) == 'Style' and e.attrib.get('TargetType', '').endswith(tag) for e in app_root.iter()) if app_root is not None else False
    check('Global implicit style is defined for ' + tag, found)
check('Buttons share one reusable rounded Android-style interaction template', 'x:Key="AppButtonStyle"' in app_text and 'CornerRadius="12"' in app_text and 'IsMouseOver' in app_text and 'IsPressed' in app_text)
textblock_style = next((e for e in app_root.iter() if local_name(e) == 'Style' and e.attrib.get(X_NS + 'Key') == 'AppTextBlockStyle'), None) if app_root is not None else None
textblock_forces_foreground = any(local_name(e) == 'Setter' and e.attrib.get('Property') == 'Foreground' for e in textblock_style.iter()) if textblock_style is not None else True
check('TextBlock foreground inherits from its parent to preserve contrast inside colored controls', textblock_style is not None and not textblock_forces_foreground)
check('Tables inherit virtualization and both scroll axes from the global style', 'EnableRowVirtualization' in app_text and 'EnableColumnVirtualization' in app_text and 'ScrollViewer.VerticalScrollBarVisibility' in app_text and 'ScrollViewer.HorizontalScrollBarVisibility' in app_text)
check('Default ScrollViewer behavior enables scrolling when content exceeds the viewport', '<Style TargetType="ScrollViewer">' in app_text and 'VerticalScrollBarVisibility" Value="Auto"' in app_text and 'HorizontalScrollBarVisibility" Value="Auto"' in app_text)
check('Table defaults use complete vertical and horizontal rules', 'GridLinesVisibility" Value="All"' in app_text and 'AppGridLineBrush' in app_text)

# Parse every XAML page/window and verify all page roots use RTL and shared surfaces.
excluded_scan_dirs = {'baseline', 'android_reference', 'qa_logs', '.git'}
xaml_files = sorted(path for path in ROOT.rglob('*.xaml')
                    if not any(part in excluded_scan_dirs for part in path.relative_to(ROOT).parts))
parsed = {}
all_xml_ok = True
for path in xaml_files:
    try:
        parsed[path] = ET.parse(path).getroot()
    except Exception as exc:
        all_xml_ok = False
        print('XAML ERROR:', path.relative_to(ROOT), exc)
check('All WPF XAML files parse (%d files)' % len(xaml_files), all_xml_ok and len(xaml_files) >= 35)
for path, root in parsed.items():
    if local_name(root) in ('Window', 'UserControl'):
        check('RTL root: ' + path.relative_to(ROOT).as_posix(), root.attrib.get('FlowDirection') == 'RightToLeft')
        bg = root.attrib.get('Background')
        if path.name == 'PinLockWindow.xaml':
            check('Secure PIN window retains its dark high-contrast surface', bg == '#1B2430')
        else:
            check('Shared background surface: ' + path.relative_to(ROOT).as_posix(), bg == '{StaticResource AppBackgroundBrush}')

# Local styles must extend, not replace, the app-wide control styles.
base_keys = {
    'Button': 'AppButtonStyle', 'TextBox': 'AppTextBoxStyle', 'ComboBox': 'AppComboBoxStyle',
    'PasswordBox': 'AppPasswordBoxStyle', 'DataGrid': 'AppDataGridStyle',
    'DataGridCell': 'AppDataGridCellStyle', 'DataGridColumnHeader': 'AppDataGridHeaderStyle',
    'DataGridRow': 'AppDataGridRowStyle'
}
local_style_ok = True
for path, root in parsed.items():
    if path.name == 'App.xaml':
        continue
    for style in (e for e in root.iter() if local_name(e) == 'Style'):
        target = style.attrib.get('TargetType', '')
        target_name = target.split(':')[-1]
        if target_name in base_keys:
            expected = '{StaticResource ' + base_keys[target_name] + '}'
            if style.attrib.get('BasedOn') != expected:
                local_style_ok = False
                print('STYLE ERROR:', path.relative_to(ROOT), target_name, 'does not inherit', expected)
check('Local button, input and table styles inherit shared application styles', local_style_ok)

# Every data table must remain in a bounded layout and virtualize/scroll internally.
datagrid_count = 0
datagrid_layout_ok = True
for path, root in parsed.items():
    for element in root.iter():
        if local_name(element) != 'DataGrid':
            continue
        datagrid_count += 1
        # Parent tree walk: DataGrid must not be hosted inside a StackPanel or outer ScrollViewer.
        parent_map = {child: parent for parent in root.iter() for child in list(parent)}
        parent = parent_map.get(element)
        chain = []
        while parent is not None:
            chain.append(local_name(parent))
            parent = parent_map.get(parent)
        if 'StackPanel' in chain or 'ScrollViewer' in chain:
            datagrid_layout_ok = False
            print('LAYOUT ERROR:', path.relative_to(ROOT), 'DataGrid ancestor:', chain)
        # Inline settings, if present, must not turn off horizontal/vertical scrolling.
        if element.attrib.get('ScrollViewer.VerticalScrollBarVisibility') == 'Disabled':
            datagrid_layout_ok = False
        if element.attrib.get('ScrollViewer.HorizontalScrollBarVisibility') == 'Disabled':
            datagrid_layout_ok = False
check('All %d data tables retain bounded layouts and native grid scrolling' % datagrid_count, datagrid_count >= 15 and datagrid_layout_ok)

# Check layout corrections and screen-wide scroll routes.
check('Statistics view gives its DataGrid a star-sized row instead of StackPanel expansion', 'gridRecords" Grid.Row="2"' in read('Views/Pages/StatisticsView.xaml') and '<RowDefinition Height="*" />' in read('Views/Pages/StatisticsView.xaml'))
check('Printing/copying grid is placed in a star-sized row, not an unbounded StackPanel', 'DataGrid Grid.Row="1" x:Name="gridRecords"' in read('Views/Pages/PrintingCopyingView.xaml'))
check('Main navigation exposes the seven desktop destinations on equally allocated tabs',
      '<UniformGrid Rows="1" Columns="7" FlowDirection="RightToLeft"' in read('Views/MainWindow.xaml')
      and all(x in read('Views/MainWindow.xaml') for x in ['btnTabOperations', 'btnTabProgramming', 'btnTabPrinting']))
check('Dashboard has an independently vertically scrollable card workspace', 'ScrollViewer Grid.Row="1" VerticalScrollBarVisibility="Auto"' in read('Views/Pages/DashboardView.xaml'))
check('Account categories retain a dedicated scroll area', '<ScrollViewer VerticalScrollBarVisibility="Auto"' in read('Views/Pages/AccountsView.xaml'))
check('Settings navigation and settings fields remain independently scrollable', read('Views/Pages/SettingsView.xaml').count('<ScrollViewer') >= 2)
check('Invoice and product list grids are explicitly virtualized and scroll both axes', 'VirtualizingPanel.VirtualizationMode' in read('Views/Pages/InvoicesView.xaml') and 'VirtualizingPanel.VirtualizationMode' in read('Views/Pages/ProductsView.xaml') and 'ScrollViewer.HorizontalScrollBarVisibility' in read('Views/Pages/InvoicesView.xaml') and 'ScrollViewer.HorizontalScrollBarVisibility' in read('Views/Pages/ProductsView.xaml'))
for rel in ['Views/PartyVoucherWindow.xaml', 'Views/OwnerSecurityWindow.xaml', 'Views/CustomAccountCategoryEditorWindow.xaml', 'Views/PrintingRecordEditorWindow.xaml', 'Views/DailyJournalEditorWindow.xaml', 'Views/StockAdjustmentWindow.xaml']:
    check('Long dialog content can scroll: ' + rel, '<ScrollViewer' in read(rel))

# StaticResource App* links in XAML must resolve to an application key.
resource_refs_ok = True
for path in xaml_files:
    if path.name == 'App.xaml':
        continue
    text = path.read_text(encoding='utf-8-sig')
    for key in re.findall(r'\{StaticResource\s+(App[A-Za-z0-9_]+)\}', text):
        if key not in app_keys:
            resource_refs_ok = False
            print('RESOURCE ERROR:', path.relative_to(ROOT), 'missing key', key)
check('All App* StaticResource references resolve to declared application resources', resource_refs_ok)

# Stage-specific verification must be enforced before NuGet restore and MSBuild in CI.
workflow = read('.github/workflows/build-windows.yml')
check('Windows CI invokes Stage 12 design verifier before NuGet restore/build', 'verify-stage12-visual-design.py' in workflow and workflow.index('verify-stage12-visual-design.py') < workflow.index('Restore NuGet packages'))
check('Windows CI retains the x86 Release rebuild after all source verifiers', 'msbuild .\\Rashidi.Accountant.Windows.sln /m /t:Rebuild /p:Configuration=Release /p:Platform=x86' in workflow)

print('RESULT: %d passed, %d failed.' % (PASS, FAIL))
print('LIMITATION: static XML/resource/layout checks only. This verifier does not compile C#, generate WPF BAML, launch Windows UI or prove printer/runtime behavior.')
sys.exit(1 if FAIL else 0)
