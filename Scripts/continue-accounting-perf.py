from pathlib import Path
p=Path(__file__).resolve().parents[1]
service=p/'Services/AccountingWorkspaceService.cs'
s=service.read_text(encoding='utf-8-sig')
# EnsureDefaultStructures: load both collections in one SQLite snapshot.
s=s.replace('''            var accounts = ReadCollection("accounts");
            var warehouses = ReadCollection("warehouses");''','''            var defaultsSnapshot = ReadCollections("accounts", "warehouses");
            var accounts = defaultsSnapshot["accounts"];
            var warehouses = defaultsSnapshot["warehouses"];''',1)
# Add overload using an already-read store for date lock validation.
old='''        private void EnsureMutationDateAllowed(string date, string operation)
        {
            var store = ReadStore();
            var boundary = (string)store["closedUpToDate"] ?? String.Empty;
            if (AnnualClosingEngine.IsMutationDateLocked(date, boundary))
                throw new InvalidOperationException("الفترة حتى " + boundary + " مغلقة سنوياً؛ لا يمكن " + (operation ?? "تعديل البيانات") + " بتاريخ " + date + ". راجع الأرشيف السنوي.");
        }'''
new='''        private void EnsureMutationDateAllowed(string date, string operation)
        {
            EnsureMutationDateAllowed(date, operation, ReadStore());
        }

        private static void EnsureMutationDateAllowed(string date, string operation, JObject store)
        {
            var boundary = (string)(store == null ? null : store["closedUpToDate"]) ?? String.Empty;
            if (AnnualClosingEngine.IsMutationDateLocked(date, boundary))
                throw new InvalidOperationException("الفترة حتى " + boundary + " مغلقة سنوياً؛ لا يمكن " + (operation ?? "تعديل البيانات") + " بتاريخ " + date + ". راجع الأرشيف السنوي.");
        }'''
assert old in s
s=s.replace(old,new,1)
# Bulk snapshot daily closing refresh methods. Keep snapshots coherent for large transaction/invoice tables.
start=s.index('        private List<LocalMutation> BuildDailyClosingRefreshMutationsAfterBatch(')
end=s.index('        private List<LocalMutation> BuildDailyClosingRefreshMutations(string date, IList<JObject> accounts,',start)
new_methods='''        private List<LocalMutation> BuildDailyClosingRefreshMutationsAfterBatch(string date,
            IList<LocalMutation> sourceMutations, long now)
        {
            var snapshot = ReadCollections("accounts", "transactions", "invoices", "dailyClosings");
            var transactionMap = snapshot["transactions"].ToDictionary(x => (string)x["id"] ?? String.Empty,
                x => (JObject)x.DeepClone(), StringComparer.Ordinal);
            var invoiceMap = snapshot["invoices"].ToDictionary(x => (string)x["id"] ?? String.Empty,
                x => (JObject)x.DeepClone(), StringComparer.Ordinal);
            foreach (var mutation in sourceMutations ?? new List<LocalMutation>())
            {
                if (mutation == null || (mutation.Collection != "transactions" && mutation.Collection != "invoices")) continue;
                var target = mutation.Collection == "transactions" ? transactionMap : invoiceMap;
                if (mutation.Operation == "DELETE") { target.Remove(mutation.Id ?? String.Empty); continue; }
                if (mutation.Operation == "UPSERT" && !String.IsNullOrWhiteSpace(mutation.RawJson))
                    target[mutation.Id] = JObject.Parse(mutation.RawJson);
            }
            return BuildDailyClosingRefreshMutations(date, snapshot["accounts"], transactionMap.Values.ToList(),
                invoiceMap.Values.ToList(), ReadStore(), now, snapshot["dailyClosings"]);
        }

        private List<LocalMutation> BuildDailyClosingRefreshMutationsAfterRestore(string date,
            IList<JObject> changedTransactions, IList<JObject> changedInvoices, long now)
        {
            var snapshot = ReadCollections("accounts", "transactions", "invoices", "dailyClosings");
            var transactionMap = snapshot["transactions"].ToDictionary(x => (string)x["id"] ?? String.Empty,
                x => (JObject)x.DeepClone(), StringComparer.Ordinal);
            foreach (var changed in changedTransactions ?? new List<JObject>())
                if (changed != null && !String.IsNullOrWhiteSpace((string)changed["id"])) transactionMap[(string)changed["id"]] = (JObject)changed.DeepClone();
            var invoiceMap = snapshot["invoices"].ToDictionary(x => (string)x["id"] ?? String.Empty,
                x => (JObject)x.DeepClone(), StringComparer.Ordinal);
            foreach (var changed in changedInvoices ?? new List<JObject>())
                if (changed != null && !String.IsNullOrWhiteSpace((string)changed["id"])) invoiceMap[(string)changed["id"]] = (JObject)changed.DeepClone();
            return BuildDailyClosingRefreshMutations(date, snapshot["accounts"], transactionMap.Values.ToList(),
                invoiceMap.Values.ToList(), ReadStore(), now, snapshot["dailyClosings"]);
        }

'''
s=s[:start]+new_methods+s[end:]
# Make existing closing builder delegate to overload with a preloaded closing list.
old='''        private List<LocalMutation> BuildDailyClosingRefreshMutations(string date, IList<JObject> accounts,
            IList<JObject> transactions, IList<JObject> invoices, JObject store, long now)
        {
            var normalizedDate = ServiceDailyInvoiceEngine.NormalizeDate(date);
            var result = new List<LocalMutation>();
            var activeClosings = ReadCollection("dailyClosings").Where(x => !MoneyMath.B(x, "isDeleted") &&
                !MoneyMath.B(x, "isArchived") && ServiceDailyInvoiceEngine.NormalizeDate((string)x["date"]) == normalizedDate).ToList();'''
new='''        private List<LocalMutation> BuildDailyClosingRefreshMutations(string date, IList<JObject> accounts,
            IList<JObject> transactions, IList<JObject> invoices, JObject store, long now)
        {
            return BuildDailyClosingRefreshMutations(date, accounts, transactions, invoices, store, now, ReadCollection("dailyClosings"));
        }

        private List<LocalMutation> BuildDailyClosingRefreshMutations(string date, IList<JObject> accounts,
            IList<JObject> transactions, IList<JObject> invoices, JObject store, long now, IList<JObject> closingRows)
        {
            var normalizedDate = ServiceDailyInvoiceEngine.NormalizeDate(date);
            var result = new List<LocalMutation>();
            var activeClosings = (closingRows ?? new List<JObject>()).Where(x => !MoneyMath.B(x, "isDeleted") &&
                !MoneyMath.B(x, "isArchived") && ServiceDailyInvoiceEngine.NormalizeDate((string)x["date"]) == normalizedDate).ToList();'''
assert old in s
s=s.replace(old,new,1)
# RestoreArchivedInvoice: use one multi-collection snapshot.
old='''            var invoices = ReadCollection("invoices").ToList();
            var invoice = invoices.FirstOrDefault(x => String.Equals((string)x["id"], invoiceId, StringComparison.Ordinal));'''
new='''            var restoreSnapshot = ReadCollections("invoices", "products", "accounts", "stockMovements", "stockAdjustments", "transactions", "dailyClosings");
            var invoices = restoreSnapshot["invoices"].ToList();
            var invoice = invoices.FirstOrDefault(x => String.Equals((string)x["id"], invoiceId, StringComparison.Ordinal));'''
assert old in s
s=s.replace(old,new,1)
old='''            var products = ReadCollection("products").ToList();
            var accounts = ReadCollection("accounts").ToList();
            var movements = ReadCollection("stockMovements").ToList();
            var adjustments = ReadCollection("stockAdjustments").ToList();
            var transactions = ReadCollection("transactions").ToList();'''
new='''            var products = restoreSnapshot["products"].ToList();
            var accounts = restoreSnapshot["accounts"].ToList();
            var movements = restoreSnapshot["stockMovements"].ToList();
            var adjustments = restoreSnapshot["stockAdjustments"].ToList();
            var transactions = restoreSnapshot["transactions"].ToList();'''
assert old in s
s=s.replace(old,new,1)
# Make final close refresh reuse already loaded closings from restore snapshot.
s=s.replace('''            mutations.AddRange(BuildDailyClosingRefreshMutations(date, accounts, virtualTransactionsList, virtualInvoices, store, now));''','''            mutations.AddRange(BuildDailyClosingRefreshMutations(date, accounts, virtualTransactionsList, virtualInvoices, store, now, restoreSnapshot["dailyClosings"]));''',1)
# Bulk snapshot for hard-delete archive validation: transform only method body.
method_start=s.index('        public void HardDeleteArchivedEntity(')
method_end=s.index('        public void DeleteDailyJournalEntry(', method_start)
method=s[method_start:method_end]
needle='''            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            if (!canManageEntity && !isOwner)'''
insert='''            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            // Every dependency check below operates on one parsed snapshot. This avoids rereading
            // and reparsing the complete accounting history once per dependency condition.
            var archiveSnapshot = ReadCollections("dailyClosings", "accounts", "products", "invoices", "transactions",
                "stockMovements", "stockAdjustments", "dailyJournalEntries", "dailyRepaymentSchedules", "serviceOrders",
                "printingCopyRecordsV31");
            var closings = archiveSnapshot["dailyClosings"];
            var accounts = archiveSnapshot["accounts"];
            var products = archiveSnapshot["products"];
            var invoices = archiveSnapshot["invoices"];
            var transactions = archiveSnapshot["transactions"];
            var stockMovements = archiveSnapshot["stockMovements"];
            var stockAdjustments = archiveSnapshot["stockAdjustments"];
            var dailyJournalEntries = archiveSnapshot["dailyJournalEntries"];
            var dailyRepaymentSchedules = archiveSnapshot["dailyRepaymentSchedules"];
            var serviceOrders = archiveSnapshot["serviceOrders"];
            var storeSnapshot = ReadStore();

            if (!canManageEntity && !isOwner)'''
assert needle in method
method=method.replace(needle,insert,1)
for name,var in [('dailyClosings','closings'),('accounts','accounts'),('products','products'),('invoices','invoices'),('transactions','transactions'),('stockMovements','stockMovements'),('stockAdjustments','stockAdjustments'),('dailyJournalEntries','dailyJournalEntries'),('dailyRepaymentSchedules','dailyRepaymentSchedules'),('serviceOrders','serviceOrders')]:
    method=method.replace('ReadCollection("'+name+'")',var)
method=method.replace('ReadStore()', 'storeSnapshot')
# The service-order generated invoice must use the exact same base snapshot; preserve all source records.
method=method.replace('BuildDailyServiceInvoiceChanges(date, remainingOrders, null, userName)',
                      'BuildDailyServiceInvoiceChanges(date, remainingOrders, null, userName, archiveSnapshot, storeSnapshot)')
# The annual date-lock validation uses already captured store config.
method=method.replace('EnsureMutationDateAllowed((string)tx["date"] ?? String.Empty, "الحذف النهائي للحركة")',
                      'EnsureMutationDateAllowed((string)tx["date"] ?? String.Empty, "الحذف النهائي للحركة", storeSnapshot)')
method=method.replace('EnsureMutationDateAllowed((string)entry["date"] ?? String.Empty, "الحذف النهائي لقيد اليومية")',
                      'EnsureMutationDateAllowed((string)entry["date"] ?? String.Empty, "الحذف النهائي لقيد اليومية", storeSnapshot)')
method=method.replace('EnsureMutationDateAllowed(orderDate ?? String.Empty, "الحذف النهائي لطلب الخدمة")',
                      'EnsureMutationDateAllowed(orderDate ?? String.Empty, "الحذف النهائي لطلب الخدمة", storeSnapshot)')
method=method.replace('EnsureMutationDateAllowed(invoiceDate, "الحذف النهائي للفاتورة")',
                      'EnsureMutationDateAllowed(invoiceDate, "الحذف النهائي للفاتورة", storeSnapshot)')
# The service invoice BuildDelete gets already cached rows and store instead of repeated reads.
method=method.replace('InvoicePostingEngine.BuildDelete(invoiceForDelete, ReadCollection("products").ToList(),\n                    ReadCollection("stockMovements").ToList(), invoiceList, ReadCollection("transactions").ToList(), ReadStore())',
                      'InvoicePostingEngine.BuildDelete(invoiceForDelete, products.ToList(), stockMovements.ToList(), invoiceList, transactions.ToList(), storeSnapshot)')
s=s[:method_start]+method+s[method_end:]
# Async wrappers for remaining UI-triggered accounting operations.
anchor='''        public Task HardDeleteArchivedEntityAsync(string entityType, string id, bool canManageTrashArchive,
            bool canManageEntity, bool isOwner, string userName)
        {
            return Task.Run(() => HardDeleteArchivedEntity(entityType, id, canManageTrashArchive, canManageEntity, isOwner, userName));
        }'''
extra='''        public Task RestoreArchivedInvoiceAsync(string id) { return Task.Run(() => RestoreArchivedInvoice(id)); }
        public Task ArchiveAccountAsync(string id) { return Task.Run(() => ArchiveAccount(id)); }
        public Task ArchiveProductAsync(string id) { return Task.Run(() => ArchiveProduct(id)); }
        public Task ArchiveDailyJournalEntryAsync(string id) { return Task.Run(() => ArchiveDailyJournalEntry(id)); }
        public Task ArchiveDailyClosingAsync(string id) { return Task.Run(() => ArchiveDailyClosing(id)); }
        public Task DeleteInvoiceAsync(string id) { return Task.Run(() => DeleteInvoice(id)); }
        public Task DeleteDailyClosingAsync(string id, long nowEpochMillis) { return Task.Run(() => DeleteDailyClosing(id, nowEpochMillis)); }
'''
# avoid duplicate wrapper declarations
for declaration in ['public Task RestoreArchivedInvoiceAsync(', 'public Task ArchiveAccountAsync(', 'public Task ArchiveProductAsync(', 'public Task ArchiveDailyJournalEntryAsync(', 'public Task ArchiveDailyClosingAsync(', 'public Task DeleteInvoiceAsync(']:
    if declaration in s: extra=extra.replace('        '+declaration, '        // ALREADY_PRESENT '+declaration)
# remove duplicate existing wrappers in extra lines individually
extra='\n'.join(line for line in extra.splitlines() if 'ALREADY_PRESENT' not in line)+'\n'
assert anchor in s
s=s.replace(anchor,extra+anchor,1)
service.write_text(s,encoding='utf-8-sig')
print('patched accounting service',len(s))
