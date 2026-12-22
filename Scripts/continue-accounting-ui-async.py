from pathlib import Path
p=Path(__file__).resolve().parents[1]
main=p/'Views/MainWindow.xaml.cs'
s=main.read_text(encoding='utf-8-sig')
# Add status generation field.
s=s.replace('''        private int _archiveLoadGeneration;''','''        private int _statusLoadGeneration;
        private int _archiveLoadGeneration;''',1)
# Account event must never invoke heavy synchronous workspace writes on the dispatcher.
s=s.replace('accounts.AccountActionRequested += HandleAccountAction;',
            'accounts.AccountActionRequested += action => SafeFireAndForget(HandleAccountActionAsync(action), "إجراء الحساب");',1)
s=s.replace('private void HandleAccountAction(string action)', 'private async Task HandleAccountActionAsync(string action)',1)
s=s.replace('_workspace.ArchiveAccount(accountId); LoadRows(); SafeFireAndForget(TrySyncAsync(false), "مزامنة أرشفة الحساب");',
            'await _workspace.ArchiveAccountAsync(accountId); LoadRows(); SafeFireAndForget(TrySyncAsync(false), "مزامنة أرشفة الحساب");',1)
s=s.replace('_workspace.RestoreAccount(accountId); _accountCategoryFilter = "all";',
            'await _workspace.RestoreAccountAsync(accountId); _accountCategoryFilter = "all";',1)
s=s.replace('_workspace.DeleteUnusedAccount(accountId); LoadRows(); SafeFireAndForget(TrySyncAsync(false), "مزامنة حذف الحساب");',
            'await _workspace.DeleteUnusedAccountAsync(accountId); LoadRows(); SafeFireAndForget(TrySyncAsync(false), "مزامنة حذف الحساب");',1)
# Product screen expensive setup and event handlers are asynchronous.
old='''                var store = ReadStore();
                var deletedCategories = new HashSet<string>((store["deletedProductCategoriesV37"] as JArray ?? new JArray()).Select(x => x.ToString()), StringComparer.OrdinalIgnoreCase);
                var categories = (store["productCategories"] as JArray ?? new JArray("عام"))
                    .Select(x => x.ToString()).Where(x => !deletedCategories.Contains(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var warehouses = _workspace.ReadCollection("warehouses")
                    .Where(w => !MoneyMath.B(w, "isDeleted") && !MoneyMath.B(w, "isArchived"))
                    .Select(w => new KeyValuePair<string, string>((string)w["id"] ?? String.Empty, (string)w["name"] ?? (string)w["id"] ?? String.Empty)).ToList();
                products.SetFilterOptions(categories, warehouses);'''
new='''                SafeFireAndForget(ConfigureProductsFilterOptionsAsync(products), "إعداد مرشحات المنتجات");'''
assert old in s
s=s.replace(old,new,1)
s=s.replace('''                products.CreateCompositeRequested += (s, e) => OpenCompositeProductEditor(null);''',
            '''                products.CreateCompositeRequested += async (s, e) => await OpenCompositeProductEditorAsync(null);''',1)
old='''                products.MovementRequested += (s, e) =>
                {
                    var selectedProduct = products.SelectedProduct;
                    if (selectedProduct == null) { MessageBox.Show("حدد صنفاً أولاً لعرض حركته.", "حركة الصنف", MessageBoxButton.OK, MessageBoxImage.Information); return; }
                    try
                    {
                        var product = JObject.Parse(selectedProduct.RawJson);
                        var movementWindow = new ProductMovementWindow(product, _workspace.ReadCollection("stockMovements"), _workspace.ReadCollection("warehouses"), ReadStore(), _session.Name, HasPermission("export_share_pdf")) { Owner = this };
                        movementWindow.ShowDialog();
                    }
                    catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر عرض حركة الصنف", ex, "تعذر عرض حركة الصنف. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                };'''
new='''                products.MovementRequested += async (s, e) =>
                {
                    var selectedProduct = products.SelectedProduct;
                    if (selectedProduct == null) { MessageBox.Show("حدد صنفاً أولاً لعرض حركته.", "حركة الصنف", MessageBoxButton.OK, MessageBoxImage.Information); return; }
                    try
                    {
                        var product = JObject.Parse(selectedProduct.RawJson);
                        var snapshot = await Task.Run(() => new { Movements = _workspace.ReadCollection("stockMovements"), Warehouses = _workspace.ReadCollection("warehouses"), Store = ReadStore() });
                        var movementWindow = new ProductMovementWindow(product, snapshot.Movements, snapshot.Warehouses, snapshot.Store, _session.Name, HasPermission("export_share_pdf")) { Owner = this };
                        movementWindow.ShowDialog();
                    }
                    catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر عرض حركة الصنف", ex, "تعذر عرض حركة الصنف. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                };'''
assert old in s
s=s.replace(old,new,1)
s=s.replace('''                products.ArchiveProductRequested += (s, e) => { if (RequireSensitiveActionPin("أرشفة الصنف")) ArchiveSelectedProduct(); };
                products.DeleteProductRequested += (s, e) => { if (RequireSensitiveActionPin("حذف الصنف")) DeleteSelectedProduct(); };
                products.RestoreProductRequested += (s, e) => RestoreSelectedProduct();''',
'''                products.ArchiveProductRequested += async (s, e) => { if (RequireSensitiveActionPin("أرشفة الصنف")) await ArchiveSelectedProductAsync(); };
                products.DeleteProductRequested += async (s, e) => { if (RequireSensitiveActionPin("حذف الصنف")) await DeleteSelectedProductAsync(); };
                products.RestoreProductRequested += async (s, e) => await RestoreSelectedProductAsync();''',1)
# Archive restore handlers use background service wrappers.
s=s.replace('''                archive.RestoreRequested += item =>
                {
                    if (item == null || !item.RestoreAllowed) return;
                    try
                    {
                        switch (item.EntityType)
                        {
                            case "account": _workspace.RestoreAccount(item.Id); break;
                            case "invoice": _workspace.RestoreArchivedInvoice(item.Id); break;
                            case "product": _workspace.RestoreProduct(item.Id); break;
                            case "transaction": _workspace.RestoreArchivedManualTransaction(item.Id); break;
                            case "daily_journal": _workspace.RestoreDailyJournalEntry(item.Id); break;
                            case "daily_closing": _workspace.RestoreDailyClosing(item.Id); break;
                            case "service_order": _workspace.RestoreServiceOrder(item.Id, _session == null ? "" : _session.Name); break;
                            default: throw new InvalidOperationException("لا توجد آلية استعادة آمنة لهذا النوع.");
                        }
                        refreshArchive();
                        SafeFireAndForget(TrySyncAsync(false), "مزامنة استعادة الأرشيف");
                    }
                    catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذرت استعادة السجل", ex, "لم يتغيّر السجل. راجع سبب الاستعادة وتأكد من عدم وجود قيد مرتبط."); }
                };''',
'''                archive.RestoreRequested += item =>
                {
                    if (item == null || !item.RestoreAllowed) return;
                    SafeFireAndForget(RestoreArchiveItemAsync(item, refreshArchive), "استعادة سجل الأرشيف");
                };''',1)
s=s.replace('''                archive.HardDeleteRequested += item =>
                {''','''                archive.HardDeleteRequested += item =>
                {''',1)
# Convert hard-delete body final mutation to asynchronous call; replace only exact service call.
s=s.replace('''                        _workspace.HardDeleteArchivedEntity(item.EntityType, item.Id,
                            HasPermission("manage_trash_archive"), manageEntity, isOwner,
                            _session == null ? String.Empty : _session.Name);''',
'''                        // The CPU/SQLite-heavy dependency scan runs off the UI thread.
                        SafeFireAndForget(HardDeleteArchiveItemAsync(item, manageEntity, isOwner, refreshArchive), "حذف نهائي من الأرشيف");
                        return;''',1)
# The old try/catch remains around setup only; hard-delete execution has its own handler.
# Status counts and local diagnostics use SQLite aggregates in background.
old='''        private void UpdateStatusPage(StatusView view)
        {
            if (view == null) return;
            var cloud = _session.IsLocal ? "محلي • لا اتصال سحابي" : "سحابي • " + (_sync.IsOnline ? "متصل" : "غير متصل");
            var device = _sessions == null ? "غير مسجل في السحابة" : _sessions.CurrentDeviceId;
            var total = new[] { "accounts", "products", "invoices", "transactions", "warehouses", "quotations", "dailyJournalEntries", "dailyClosings" }.Sum(c => _sync.GetCollection(c).Count);
            view.SetStatus(cloud + " • الغرفة: " + (_session.OwnerRoomKey ?? "local_trial"), device, total + " سجل • " + _sync.PendingCount + " معلق");
        }'''
new='''        private async void UpdateStatusPage(StatusView view)
        {
            if (view == null) return;
            var generation = System.Threading.Interlocked.Increment(ref _statusLoadGeneration);
            var cloud = _session.IsLocal ? "محلي • لا اتصال سحابي" : "سحابي • " + (_sync.IsOnline ? "متصل" : "غير متصل");
            var device = _sessions == null ? "غير مسجل في السحابة" : _sessions.CurrentDeviceId;
            try
            {
                var counts = await Task.Run(() => _sync.GetCollectionCounts(new[] { "accounts", "products", "invoices", "transactions", "warehouses", "quotations", "dailyJournalEntries", "dailyClosings" }));
                if (generation != System.Threading.Volatile.Read(ref _statusLoadGeneration) || !ReferenceEquals(PageHost.Content, view)) return;
                var total = counts.Values.Sum();
                view.SetStatus(cloud + " • الغرفة: " + (_session.OwnerRoomKey ?? "local_trial"), device, total + " سجل • " + _sync.PendingCount + " معلق");
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر تحميل حالة قاعدة البيانات", ex, "تعذر تحميل عدد السجلات. يمكنك متابعة العمل وسيعاد تحديث الحالة عند فتح الصفحة مجدداً."); }
        }'''
assert old in s
s=s.replace(old,new,1)
old='''        private void RunLocalDiagnostics()
        {
            try
            {
                var check = _local.IntegrityCheck();
                var text = "نتيجة فحص SQLite: " + check + Environment.NewLine +
                    "مسار القاعدة: " + _local.DatabasePath + Environment.NewLine +
                    "الحجم: " + (_local.DatabaseSizeBytes / 1048576d).ToString("N2", CultureInfo.InvariantCulture) + " MB" + Environment.NewLine +
                    "السجلات: " + new[] { "accounts", "transactions", "invoices", "products", "serviceOrders", "printingCopyRecordsV31" }.Sum(x => _sync.GetCollection(x).Count) +
                    Environment.NewLine + "العمليات المعلقة: " + _sync.PendingCount;
                MessageBox.Show(text, "تشخيص محلي", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر فحص قاعدة البيانات", ex, "تعذر فحص قاعدة البيانات. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }'''
new='''        private async void RunLocalDiagnostics()
        {
            try
            {
                var result = await Task.Run(() => new
                {
                    Integrity = _local.IntegrityCheck(),
                    Path = _local.DatabasePath,
                    Size = _local.DatabaseSizeBytes,
                    Counts = _sync.GetCollectionCounts(new[] { "accounts", "transactions", "invoices", "products", "serviceOrders", "printingCopyRecordsV31" }),
                    Pending = _sync.PendingCount
                });
                var text = "نتيجة فحص SQLite: " + result.Integrity + Environment.NewLine +
                    "مسار القاعدة: " + result.Path + Environment.NewLine +
                    "الحجم: " + (result.Size / 1048576d).ToString("N2", CultureInfo.InvariantCulture) + " MB" + Environment.NewLine +
                    "السجلات: " + result.Counts.Values.Sum() + Environment.NewLine + "العمليات المعلقة: " + result.Pending;
                MessageBox.Show(text, "تشخيص محلي", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر فحص قاعدة البيانات", ex, "تعذر فحص قاعدة البيانات. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }'''
assert old in s
s=s.replace(old,new,1)
# Main delete branches await async wrappers.
s=s.replace('''                DeleteSelectedProduct();
                return;''','''                await DeleteSelectedProductAsync();
                return;''',1)
s=s.replace('_workspace.DeleteUnusedAccount(row.Id); LoadRows(); await TrySyncAsync(false);', 'await _workspace.DeleteUnusedAccountAsync(row.Id); LoadRows(); await TrySyncAsync(false);',1)
s=s.replace('_workspace.DeleteDailyJournalEntry(row.Id); LoadRows(); await TrySyncAsync(false);', 'await _workspace.DeleteDailyJournalEntryAsync(row.Id); LoadRows(); await TrySyncAsync(false);',1)
s=s.replace('_workspace.DeleteManualTransaction(row.Id); LoadRows(); await TrySyncAsync(false);', 'await _workspace.DeleteManualTransactionAsync(row.Id); LoadRows(); await TrySyncAsync(false);',1)
s=s.replace('_workspace.DeleteQuotation(row.Id); LoadRows(); await TrySyncAsync(false);', 'await _workspace.DeleteQuotationAsync(row.Id); LoadRows(); await TrySyncAsync(false);',1)
s=s.replace('_workspace.DeleteInvoice(row.Id); LoadRows(); await TrySyncAsync(false);', 'await _workspace.DeleteInvoiceAsync(row.Id); LoadRows(); await TrySyncAsync(false);',1)
# Journal and closing actions async wrappers.
s=s.replace('_workspace.SettleDailyJournalEntry(row.Id); LoadRows(); await TrySyncAsync(false);', 'await _workspace.SettleDailyJournalEntryAsync(row.Id); LoadRows(); await TrySyncAsync(false);',1)
s=s.replace('_workspace.ArchiveDailyJournalEntry(row.Id); LoadRows(); await TrySyncAsync(false);', 'await _workspace.ArchiveDailyJournalEntryAsync(row.Id); LoadRows(); await TrySyncAsync(false);',1)
s=s.replace('_workspace.ArchiveDailyClosing(row.Id); LoadRows(); await TrySyncAsync(false);', 'await _workspace.ArchiveDailyClosingAsync(row.Id); LoadRows(); await TrySyncAsync(false);',1)
s=s.replace('_workspace.DeleteDailyClosing(row.Id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); LoadRows(); await TrySyncAsync(false);', 'await _workspace.DeleteDailyClosingAsync(row.Id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); LoadRows(); await TrySyncAsync(false);',1)
# Edit composite product can be awaited from async EditSelected.
s=s.replace('''                        OpenCompositeProductEditor(original);
                        return;''','''                        await OpenCompositeProductEditorAsync(original);
                        return;''',1)
# Replace composite window open + product action handlers with async counterparts.
old='''        private void OpenCompositeProductEditor(JObject existing)
        {
            if (!HasPermission("manage_products")) { MessageBox.Show("لا تملك صلاحية إدارة المنتجات."); return; }
            try
            {
                var editor = new CompositeProductEditorWindow(_workspace, _workspace.ReadCollection("products"), existing, HasPermission("view_product_cost")) { Owner = this };
                if (editor.ShowDialog() == true) { LoadRows(); SafeFireAndForget(TrySyncAsync(false), "مزامنة الصنف المركب"); }
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("الأصناف المركبة", ex, "تعذّرت العملية: الأصناف المركبة. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }'''
new='''        private async Task OpenCompositeProductEditorAsync(JObject existing)
        {
            if (!HasPermission("manage_products")) { MessageBox.Show("لا تملك صلاحية إدارة المنتجات."); return; }
            try
            {
                var data = await Task.Run(() => new { Products = _workspace.ReadCollection("products"), Store = ReadStore() });
                var editor = new CompositeProductEditorWindow(_workspace, data.Products, data.Store, existing, HasPermission("view_product_cost")) { Owner = this };
                if (editor.ShowDialog() == true) { LoadRows(); SafeFireAndForget(TrySyncAsync(false), "مزامنة الصنف المركب"); }
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("الأصناف المركبة", ex, "تعذّرت العملية: الأصناف المركبة. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }'''
assert old in s
s=s.replace(old,new,1)
# Async action methods use already-created wrappers and keep confirmation/permission checks on UI.
for oldname,newname,servicecall in [
('ArchiveSelectedProduct','ArchiveSelectedProductAsync','await _workspace.ArchiveProductAsync(row.Id);'),
('DeleteSelectedProduct','DeleteSelectedProductAsync','await _workspace.DeleteUnusedProductAsync(row.Id);'),
('RestoreSelectedProduct','RestoreSelectedProductAsync','await _workspace.RestoreProductAsync(row.Id);')]:
    start=s.index('        private void '+oldname+'()')
    # method ends at next known signature
    end=s.index('\n        private ',start+20)
    method=s[start:end]
    method=method.replace('private void '+oldname+'()', 'private async Task '+newname+'()')
    if oldname=='ArchiveSelectedProduct': method=method.replace('_workspace.ArchiveProduct(row.Id);',servicecall)
    elif oldname=='DeleteSelectedProduct': method=method.replace('_workspace.DeleteUnusedProduct(row.Id);',servicecall)
    else: method=method.replace('_workspace.RestoreProduct(row.Id);',servicecall)
    s=s[:start]+method+s[end:]
# Update remaining delete branch call to async product method if still present.
s=s.replace('''                DeleteSelectedProduct();
                return;''','''                await DeleteSelectedProductAsync();
                return;''')
# Add page-filter setup and safe async archive helpers before UpdateStatusPage.
anchor='''        private async void UpdateStatusPage(StatusView view)'''
helpers='''        private async Task ConfigureProductsFilterOptionsAsync(ProductsView view)
        {
            if (view == null) return;
            var data = await Task.Run(() => new { Store = ReadStore(), Warehouses = _workspace.ReadCollection("warehouses") });
            if (!ReferenceEquals(PageHost.Content, view)) return;
            var deletedCategories = new HashSet<string>((data.Store["deletedProductCategoriesV37"] as JArray ?? new JArray()).Select(x => x.ToString()), StringComparer.OrdinalIgnoreCase);
            var categories = (data.Store["productCategories"] as JArray ?? new JArray("عام"))
                .Select(x => x.ToString()).Where(x => !deletedCategories.Contains(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var warehouses = data.Warehouses.Where(w => !MoneyMath.B(w, "isDeleted") && !MoneyMath.B(w, "isArchived"))
                .Select(w => new KeyValuePair<string, string>((string)w["id"] ?? String.Empty, (string)w["name"] ?? (string)w["id"] ?? String.Empty)).ToList();
            view.SetFilterOptions(categories, warehouses);
        }

        private async Task RestoreArchiveItemAsync(ArchiveRecord item, Action refreshArchive)
        {
            try
            {
                switch (item.EntityType)
                {
                    case "account": await _workspace.RestoreAccountAsync(item.Id); break;
                    case "invoice": await _workspace.RestoreArchivedInvoiceAsync(item.Id); break;
                    case "product": await _workspace.RestoreProductAsync(item.Id); break;
                    case "transaction": await _workspace.RestoreArchivedManualTransactionAsync(item.Id); break;
                    case "daily_journal": await _workspace.RestoreDailyJournalEntryAsync(item.Id); break;
                    case "daily_closing": await _workspace.RestoreDailyClosingAsync(item.Id); break;
                    case "service_order": await _workspace.RestoreServiceOrderAsync(item.Id, _session == null ? String.Empty : _session.Name); break;
                    default: throw new InvalidOperationException("لا توجد آلية استعادة آمنة لهذا النوع.");
                }
                if (refreshArchive != null) refreshArchive();
                SafeFireAndForget(TrySyncAsync(false), "مزامنة استعادة الأرشيف");
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذرت استعادة السجل", ex, "لم يتغيّر السجل. راجع سبب الاستعادة وتأكد من عدم وجود قيد مرتبط."); }
        }

        private async Task HardDeleteArchiveItemAsync(ArchiveRecord item, bool manageEntity, bool isOwner, Action refreshArchive)
        {
            try
            {
                await _workspace.HardDeleteArchivedEntityAsync(item.EntityType, item.Id,
                    HasPermission("manage_trash_archive"), manageEntity, isOwner,
                    _session == null ? String.Empty : _session.Name);
                if (refreshArchive != null) refreshArchive();
                SafeFireAndForget(TrySyncAsync(false), "مزامنة الحذف النهائي للأرشيف");
                MessageBox.Show("تم الحذف النهائي بعد اجتياز فحوص الارتباطات.", "الأرشيف", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر الحذف النهائي", ex,
                    "لم يتم حذف السجل. قد يكون مرتبطاً بحركة أو فاتورة أو مخزون أو يوم مغلق، أو لا تملك الصلاحية المطلوبة.");
            }
        }

'''
assert anchor in s
s=s.replace(anchor,helpers+anchor,1)
# Account status page update call generation is invalidated on navigation; increment for every navigation transition.
# Existing page-change calls all go through Navigate and we avoid stale count commits by page identity anyway.
main.write_text(s,encoding='utf-8-sig')
print('patched MainWindow',len(s))
