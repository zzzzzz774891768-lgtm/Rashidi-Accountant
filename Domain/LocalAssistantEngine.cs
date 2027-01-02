using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Models;

namespace Rashidi.Accountant.Windows.Domain
{
    /// <summary>
    /// محرك مساعد محلي ذكي يعمل 100% بدون إنترنت وبدون API.
    /// يدعم:
    /// - آلة حاسبة فورية داخل المحادثة (أرقام + كلمات عربية).
    /// - ذاكرة سياق داخل الجلسة (يتذكر آخر عميل/صنف/موضوع لتفهم أسئلة المتابعة مثل "غيرها"، "ثانية"، "وكم عليه؟").
    /// - معالجة الأخطاء الإملائية (تطبيع عربي عميق + حذف التكرار + Damerau-Levenshtein + جوار الكيبورد العربي + فصل الكلمات الملتصقة).
    /// - تعامل ذكي وودود مع الرسائل القصيرة جداً (حتى حرف واحد أو رقم أو رمز أو إيموجي) بدون أي خطأ أبداً.
    /// - محادثات يومية طبيعية متنوعة لا تتكرر (ترحيبات حسب الوقت، قصص، حكم وأمثال، ألغاز، نكت، نصائح، مشاعر، دعاء، وقت وتاريخ).
    /// - استعلامات محاسبية دقيقة عن البيانات المحلية الفعلية (حسابات، أصناف، مبيعات، أرباح، مصروفات، مشتريات، ديون، مخزون، سيولة، خدمات).
    /// </summary>
    public static class LocalAssistantEngine
    {
        private static readonly object StateLock = new object();
        private static readonly Dictionary<string, int> LastReplyIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        private static readonly Random Rng = new Random();

        // ذاكرة سياق خفيفة داخل الجلسة
        private static string _lastTopic = String.Empty;
        private static string _lastAccountId = String.Empty;
        private static string _lastProductId = String.Empty;

        private static readonly string[] KnownWordsForSplit = {
            "السلام", "عليكم", "ورحمه", "الله", "وبركاته", "صباح", "الخير", "النور", "مساء",
            "مرحبا", "اهلا", "هلا", "حياك", "كيف", "حالك", "حالكم", "اخبارك", "امورك",
            "كشف", "حساب", "رصيد", "مبيعات", "مشتريات", "ارباح", "ربح", "خساره", "مصروف",
            "مصاريف", "سيوله", "صندوق", "بنك", "محفظه", "ديون", "دين", "عملاء", "زبائن",
            "مخزون", "مخزن", "ناقص", "نقص", "نفد", "اصناف", "صنف", "سعر", "متوفر", "باقي",
            "فاتوره", "فواتير", "اليوم", "امس", "البارحه", "الشهر", "السنه", "الاسبوع",
            "ملخص", "تقرير", "اغلاق", "اقفال", "جرد", "برمجه", "صيانه", "طباعه", "تصوير",
            "شكرا", "يعطيك", "العافيه", "تسلم", "ممتاز", "رائع", "مع", "السلامه", "باي",
            "من", "انت", "مساعده", "ساعدني", "اوامر", "كل", "شي", "ايش", "وش", "كم", "هل",
            "على", "عليه", "له", "لنا", "علينا", "عند", "ابغى", "اريد", "اعطني", "ورني", "طلع",
            "قصه", "حكايه", "حكمه", "مثل", "لغز", "نكته", "نصيحه", "احكي", "قول", "هات"
        };

        private static readonly Dictionary<char, string> KeyboardNeighbors = new Dictionary<char, string>
        {
            { 'ض', "صش" }, { 'ص', "ضثقشس" }, { 'ث', "صقف" }, { 'ق', "ثفغ" }, { 'ف', "قغبع" },
            { 'غ', "فعبه" }, { 'ع', "غفخح" }, { 'ه', "عخحج" }, { 'خ', "هحجد" }, { 'ح', "خجد" },
            { 'ج', "حخدل" }, { 'د', "جخ" },
            { 'ش', "ضس" }, { 'س', "شصيئ" }, { 'ي', "سثبء" }, { 'ب', "يقل" }, { 'ل', "بفا" },
            { 'ا', "لغت" }, { 'ت', "اعن" }, { 'ن', "تم" }, { 'م', "نهك" }, { 'ك', "مخجط" }, { 'ط', "كجد" },
            { 'ئ', "سشي" }, { 'ء', "يئؤ" }, { 'ؤ', "ءبر" }, { 'ر', "ؤلا" }, { 'ى', "يات" },
            { 'ة', "ونت" }, { 'و', "ةزن" }, { 'ز', "وظم" }, { 'ظ', "زك" }
        };

        public static string Answer(string prompt, IEnumerable<JObject> accounts, IEnumerable<JObject> transactions,
            IEnumerable<JObject> invoices, IEnumerable<JObject> products, IEnumerable<JObject> movements,
            IEnumerable<JObject> serviceOrders, IEnumerable<JObject> printing, JObject store, IEnumerable<JObject> dailyClosings = null, DateTime? now = null)
        {
            var currentNow = now ?? DateTime.Now;
            var today = currentNow.Date;
            var raw = (prompt ?? String.Empty).Trim();
            if (raw.Length == 0)
                return Pick("empty", EmptyPrompts);

            // 1) Instant math / calculator (e.g., "1500+2500", "50 * 20", "10000 ناقص 3500")
            var calcResult = TryEvaluateSimpleMath(raw);
            if (!String.IsNullOrEmpty(calcResult))
            {
                SetContext("math", String.Empty, String.Empty);
                return calcResult;
            }

            // 2) Single-character / pure-symbol / emoji friendly handling (never errors!)
            var clean = NormalizeDeep(raw);
            var collapsed = CollapseRepeats(clean, 1);
            if (collapsed.Length == 0)
                return HandleSymbolsOrEmoji(raw);
            if (collapsed.Length == 1)
                return HandleSingleChar(collapsed[0], currentNow);

            var segmented = SegmentGluedWords(collapsed);
            var tokens = Tokenize(segmented);

            var accountList = (accounts ?? Enumerable.Empty<JObject>()).Where(Active).ToList();
            var transactionList = (transactions ?? Enumerable.Empty<JObject>()).ToList();
            var invoiceList = (invoices ?? Enumerable.Empty<JObject>()).ToList();
            var productList = (products ?? Enumerable.Empty<JObject>()).Where(Active).ToList();
            var movementList = (movements ?? Enumerable.Empty<JObject>()).ToList();
            var serviceList = (serviceOrders ?? Enumerable.Empty<JObject>()).ToList();
            var printingList = (printing ?? Enumerable.Empty<JObject>()).ToList();
            var currency = Currency(store);

            var period = DetectPeriod(tokens, segmented, today);
            var fromText = period.From.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var toText = period.To.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var periodLabel = period.Label;

            // 3) Follow-up awareness ("غيرها" / "ثانية" / "كمل" / "غيره" / "وحدة ثانية")
            if (IsFollowUpMoreRequest(tokens, segmented))
            {
                var follow = HandleFollowUpMore(accountList, transactionList, productList, currency, currentNow);
                if (!String.IsNullOrEmpty(follow)) return follow;
            }

            // 4) Score social & creative intents
            var greetingScore = ScoreIntent(tokens, segmented, GreetingKeywords);
            var morningScore = ScoreIntent(tokens, segmented, MorningKeywords);
            var eveningScore = ScoreIntent(tokens, segmented, EveningKeywords);
            var howAreYouScore = ScoreIntent(tokens, segmented, HowAreYouKeywords);
            var thanksScore = ScoreIntent(tokens, segmented, ThanksKeywords);
            var farewellScore = ScoreIntent(tokens, segmented, FarewellKeywords);
            var identityScore = ScoreIntent(tokens, segmented, IdentityKeywords);
            var helpScore = ScoreIntent(tokens, segmented, HelpKeywords);
            var praiseScore = ScoreIntent(tokens, segmented, PraiseKeywords);
            var apologyScore = ScoreIntent(tokens, segmented, ApologyKeywords);
            var timeScore = ScoreIntent(tokens, segmented, TimeKeywords);
            var duaScore = ScoreIntent(tokens, segmented, DuaKeywords);
            var tipScore = ScoreIntent(tokens, segmented, TipKeywords);
            var jokeScore = ScoreIntent(tokens, segmented, JokeKeywords);
            var storyScore = ScoreIntent(tokens, segmented, StoryKeywords);
            var wisdomScore = ScoreIntent(tokens, segmented, WisdomKeywords);
            var riddleScore = ScoreIntent(tokens, segmented, RiddleKeywords);
            var userOkScore = ScoreIntent(tokens, segmented, UserOkKeywords);
            var testScore = ScoreIntent(tokens, segmented, TestKeywords);
            var complaintScore = ScoreIntent(tokens, segmented, ComplaintKeywords);
            var moodTiredScore = ScoreIntent(tokens, segmented, MoodTiredKeywords);
            var moodBoredScore = ScoreIntent(tokens, segmented, MoodBoredKeywords);
            var moodHappyScore = ScoreIntent(tokens, segmented, MoodHappyKeywords);
            var moodSadScore = ScoreIntent(tokens, segmented, MoodSadKeywords);
            var foodDrinkScore = ScoreIntent(tokens, segmented, FoodDrinkKeywords);
            var fridayScore = ScoreIntent(tokens, segmented, FridayKeywords);
            var laughScore = ScoreIntent(tokens, segmented, LaughKeywords);

            // 5) Score accounting / store intents
            var profitScore = ScoreIntent(tokens, segmented, ProfitKeywords);
            var salesScore = ScoreIntent(tokens, segmented, SalesKeywords);
            var purchasesScore = ScoreIntent(tokens, segmented, PurchasesKeywords);
            var debtsScore = ScoreIntent(tokens, segmented, DebtsKeywords);
            var lowStockScore = ScoreIntent(tokens, segmented, LowStockKeywords);
            var expensesScore = ScoreIntent(tokens, segmented, ExpensesKeywords);
            var liquidityScore = ScoreIntent(tokens, segmented, LiquidityKeywords);
            var topProductsScore = ScoreIntent(tokens, segmented, TopProductsKeywords);
            var serviceScore = ScoreIntent(tokens, segmented, ServiceKeywords);
            var summaryScore = ScoreIntent(tokens, segmented, SummaryKeywords);
            var accountQueryScore = ScoreIntent(tokens, segmented, AccountQueryKeywords);
            var productQueryScore = ScoreIntent(tokens, segmented, ProductQueryKeywords);
            var commandHintScore = ScoreIntent(tokens, segmented, CommandActionKeywords);

            var hasAccountingSignal = Math.Max(
                Math.Max(Math.Max(profitScore, salesScore), Math.Max(purchasesScore, debtsScore)),
                Math.Max(Math.Max(lowStockScore, expensesScore), Math.Max(liquidityScore, Math.Max(topProductsScore, Math.Max(serviceScore, Math.Max(summaryScore, Math.Max(accountQueryScore, productQueryScore))))))) >= 1.0;

            var socialPrefix = String.Empty;
            if (hasAccountingSignal && (greetingScore >= 1.0 || morningScore >= 1.0 || eveningScore >= 1.0))
                socialPrefix = BuildShortGreetingPrefix(currentNow) + "\n";

            // 6) Pure conversational, creative & daily life replies
            if (!hasAccountingSignal)
            {
                if (storyScore >= 1.0) { SetContext("story", String.Empty, String.Empty); return Pick("story", StoryPool); }
                if (riddleScore >= 1.0) { SetContext("riddle", String.Empty, String.Empty); return Pick("riddle", RiddlePool); }
                if (wisdomScore >= 1.0) { SetContext("wisdom", String.Empty, String.Empty); return Pick("wisdom", WisdomPool); }
                if (jokeScore >= 1.0) { SetContext("joke", String.Empty, String.Empty); return Pick("joke", JokeReplies); }
                if (tipScore >= 1.0) { SetContext("tip", String.Empty, String.Empty); return Pick("tip", BusinessTipReplies); }
                if (fridayScore >= 1.0) return Pick("friday", FridayReplies);
                if (morningScore >= 1.0 && tokens.Count <= 6) return Pick("morning", MorningReplies) + BuildTimeHint(currentNow, true);
                if (eveningScore >= 1.0 && tokens.Count <= 6) return Pick("evening", EveningReplies) + BuildTimeHint(currentNow, false);
                if (greetingScore >= 1.0 && howAreYouScore >= 1.0) return Pick("greet_how", GreetingAndHowReplies);
                if (greetingScore >= 1.0 && tokens.Count <= 6) return BuildSmartGreeting(currentNow);
                if (howAreYouScore >= 1.0) return Pick("how", HowAreYouReplies);
                if (laughScore >= 1.0 && tokens.Count <= 4) return Pick("laugh", LaughReplies);
                if (moodTiredScore >= 1.0) return Pick("tired", TiredReplies);
                if (moodBoredScore >= 1.0) { SetContext("story", String.Empty, String.Empty); return Pick("bored", BoredReplies) + "\n\n" + Pick("joke", JokeReplies); }
                if (moodHappyScore >= 1.0) return Pick("happy", HappyReplies);
                if (moodSadScore >= 1.0) return Pick("sad", SadReplies);
                if (foodDrinkScore >= 1.0) return Pick("food", FoodDrinkReplies);
                if (farewellScore >= 1.0) return Pick("farewell", FarewellReplies);
                if (thanksScore >= 1.0) return Pick("thanks", ThanksReplies);
                if (duaScore >= 1.0) return Pick("dua", DuaReplies);
                if (praiseScore >= 1.0) return Pick("praise", PraiseReplies);
                if (apologyScore >= 1.0) return Pick("apology", ApologyReplies);
                if (userOkScore >= 1.0 && tokens.Count <= 5) return Pick("user_ok", UserOkReplies);
                if (testScore >= 1.0 && tokens.Count <= 5) return Pick("test", TestReplies);
                if (complaintScore >= 1.0) return Pick("complaint", ComplaintReplies);
                if (timeScore >= 1.0) return FormatDateTimeAnswer(currentNow);
                if (identityScore >= 1.0) return Pick("identity", IdentityReplies);
                if (helpScore >= 1.0) return BuildHelpMessage();
                if (commandHintScore >= 1.0) return BuildCommandSafetyGuide(raw);
            }

            // 7) Action command preview (never mutates data without confirmation)
            if (commandHintScore >= 1.5 && (HasAmountToken(segmented) || accountQueryScore >= 1.0))
            {
                var actionPreview = TryBuildActionPreview(segmented, accountList, currency);
                if (!String.IsNullOrEmpty(actionPreview))
                    return socialPrefix + actionPreview;
            }

            // 8) Specific product lookup
            if (productQueryScore >= 1.0 || (lowStockScore < 1.0 && topProductsScore < 1.0 && HasAnyExact(tokens, "سعر", "متوفر", "موجود", "كميه", "كود", "باركود", "مخزون")))
            {
                var productAnswer = TryAnswerProductLookup(tokens, segmented, productList, currency);
                if (!String.IsNullOrEmpty(productAnswer))
                    return socialPrefix + productAnswer;
            }

            // 9) Specific account lookup
            if (accountQueryScore >= 1.0)
            {
                var accountAnswer = TryAnswerAccountLookup(tokens, segmented, accountList, transactionList, currency);
                if (!String.IsNullOrEmpty(accountAnswer))
                    return socialPrefix + accountAnswer;
            }

            // 10) Core financial reports
            if (profitScore >= 1.0)
            {
                SetContext("profit", String.Empty, String.Empty);
                var report = Build("profit_loss", fromText, toText, accountList, transactionList, invoiceList, productList, movementList, serviceList, printingList, store, dailyClosings);
                var profit = FindMetric(report, "صافي الربح");
                var netSales = FindMetric(report, "صافي المبيعات");
                var expensesValue = FindMetric(report, "المصروفات");
                var state = profit >= 0 ? "ربح" : "خسارة";
                return socialPrefix + Pick("profit_intro", ProfitIntros) + " (" + periodLabel + "):\n" +
                    "• صافي المبيعات: " + F(netSales) + currency + "\n" +
                    "• المصروفات: " + F(expensesValue) + currency + "\n" +
                    "• صافي النتيجة: " + state + " " + F(Math.Abs(profit)) + currency + "\n\n" +
                    "هذه قراءة من القيود والفواتير المحفوظة محلياً، وقد تتأثر بأي أرصدة افتتاحية غير مرحّلة أو سجلات ناقصة.";
            }
            if (salesScore >= 1.0)
            {
                SetContext("sales", String.Empty, String.Empty);
                var report = Build("sales_rep", fromText, toText, accountList, transactionList, invoiceList, productList, movementList, serviceList, printingList, store, dailyClosings);
                return socialPrefix + Pick("sales_intro", SalesIntros) + " (" + periodLabel + "):\n" +
                    MetricLines(report) + "\n\nتتضمن النتيجة فواتير البيع ومعاملات المرتجع المسجلة في هذه الفترة، ولا تُضاف فاتورة البرمجة والطباعة مرتين.";
            }
            if (purchasesScore >= 1.0)
            {
                SetContext("purchases", String.Empty, String.Empty);
                var report = Build("purchases_rep", fromText, toText, accountList, transactionList, invoiceList, productList, movementList, serviceList, printingList, store, dailyClosings);
                return socialPrefix + Pick("purchases_intro", PurchasesIntros) + " (" + periodLabel + "):\n" + MetricLines(report);
            }
            if (debtsScore >= 1.0)
            {
                SetContext("debts", String.Empty, String.Empty);
                var report = Build("customers", "2000-01-01", toText, accountList, transactionList, invoiceList, productList, movementList, serviceList, printingList, store, dailyClosings);
                var rows = report.Rows ?? new List<CloudRow>();
                rows = rows.Where(x => x != null && !String.Equals(x.Status, "deleted", StringComparison.OrdinalIgnoreCase)).ToList();
                var debtors = rows.Where(x => Parse(x.Total) < -0.005d).OrderBy(x => Parse(x.Total)).Take(8).ToList();
                var creditors = rows.Where(x => Parse(x.Total) > 0.005d).OrderByDescending(x => Parse(x.Total)).Take(8).ToList();
                return socialPrefix + "أرصدة حسابات العملاء حتى " + toText + ":\n" +
                    "• عدد حسابات العملاء: " + rows.Count.ToString(CultureInfo.InvariantCulture) + "\n" +
                    "• مبالغ مستحقة لنا لدى العملاء: " + F(rows.Where(x => Parse(x.Total) < -0.005d).Sum(x => Math.Abs(Parse(x.Total)))) + currency + "\n" +
                    "• مبالغ مستحقة علينا: " + F(rows.Where(x => Parse(x.Total) > 0.005d).Sum(x => Parse(x.Total))) + currency + "\n" +
                    "أكبر المبالغ المستحقة لنا لدى العملاء:\n" + FormatRows(debtors) + "\n" +
                    (creditors.Count > 0 ? "أكبر المبالغ المستحقة للعملاء لدينا:\n" + FormatRows(creditors) + "\n" : String.Empty) +
                    "\nالأرصدة معروضة بصيغة ما لنا وما علينا؛ راجع كشف الحساب قبل التسوية.";
            }
            if (lowStockScore >= 1.0)
            {
                SetContext("low_stock", String.Empty, String.Empty);
                var report = Build("low_stock", fromText, toText, accountList, transactionList, invoiceList, productList, movementList, serviceList, printingList, store, dailyClosings);
                var rows = report.Rows ?? new List<CloudRow>();
                return socialPrefix + "الأصناف عند حد التنبيه أو تحته: " + rows.Count.ToString(CultureInfo.InvariantCulture) + " صنف.\n" + FormatRows(rows.Take(12).ToList()) +
                    (rows.Count == 0 ? "\nممتاز! لا توجد أصناف وصلت إلى الحد الأدنى وفق الكميات الحالية." : String.Empty);
            }
            if (expensesScore >= 1.0)
            {
                SetContext("expenses", String.Empty, String.Empty);
                var report = Build("expenses_rep", fromText, toText, accountList, transactionList, invoiceList, productList, movementList, serviceList, printingList, store, dailyClosings);
                return socialPrefix + Pick("expenses_intro", ExpensesIntros) + " (" + periodLabel + "):\n" + MetricLines(report) + "\n\nالمصروفات هنا مبنية على الحسابات المصنفة مصروفات في دليل الحسابات والقيود النشطة.";
            }
            if (liquidityScore >= 1.0)
            {
                SetContext("liquidity", String.Empty, String.Empty);
                var report = Build("cashboxes_banks_rep", "2000-01-01", toText, accountList, transactionList, invoiceList, productList, movementList, serviceList, printingList, store, dailyClosings);
                var rows = report.Rows ?? new List<CloudRow>();
                return socialPrefix + "أرصدة أوعية السيولة حتى " + toText + ":\n" + FormatRows(rows) + "\nالإجمالي وفق أرصدة الحسابات: " + F(report.GrandTotal) + currency;
            }
            if (topProductsScore >= 1.0)
            {
                SetContext("products", String.Empty, String.Empty);
                var report = Build("products_perf", fromText, toText, accountList, transactionList, invoiceList, productList, movementList, serviceList, printingList, store, dailyClosings);
                return socialPrefix + "أداء المنتجات للفترة " + periodLabel + ":\n" + FormatRows((report.Rows ?? new List<CloudRow>()).Take(10).ToList());
            }
            if (serviceScore >= 1.0)
            {
                SetContext("services", String.Empty, String.Empty);
                var delivered = serviceList.Where(x => { var dd = ServiceDailyInvoiceEngine.NormalizeDateStrict(S(x, "deliveredDate")); if (dd.Length != 10) dd = ServiceDailyInvoiceEngine.NormalizeDateStrict(S(x, "date")); return Active(x) && S(x, "status") == "delivered" && dd.Length == 10 && InRange(dd, fromText, toText); }).ToList();
                var printRows = printingList.Where(x => Active(x) && InRange(S(x, "date"), fromText, toText)).ToList();
                return socialPrefix + "خدمات البرمجة والطباعة للفترة " + periodLabel + ":\n" +
                    "• طلبات تمت تسليمها: " + delivered.Count.ToString(CultureInfo.InvariantCulture) + "\n" +
                    "• إجمالي طلبات التسليم المسجلة: " + F(delivered.Sum(x => D(x, "price") * Math.Max(1d, Math.Min(1000000000d, Math.Round(D(x, "qty")))))) + currency + "\n" +
                    "• عمليات الطباعة والتصوير: " + printRows.Count.ToString(CultureInfo.InvariantCulture) + "\n" +
                    "• دخل الطباعة المسجل: " + F(printRows.Sum(x => D(x, "price"))) + currency + "\n" +
                    "ملاحظة: قيمة الأوراق للتوثيق فقط؛ دخل العملية يُقرأ من price ولا يُضرب في paperCount.";
            }

            // Direct name lookup (user typed just a customer or product name)
            var directAccount = TryAnswerAccountLookup(tokens, segmented, accountList, transactionList, currency, true);
            if (!String.IsNullOrEmpty(directAccount))
                return socialPrefix + directAccount;

            var directProduct = TryAnswerProductLookup(tokens, segmented, productList, currency, true);
            if (!String.IsNullOrEmpty(directProduct))
                return socialPrefix + directProduct;

            if (summaryScore >= 1.0)
            {
                SetContext("summary", String.Empty, String.Empty);
                var daily = Build("daily_summary_rep", fromText, toText, accountList, transactionList, invoiceList, productList, movementList, serviceList, printingList, store, dailyClosings);
                return socialPrefix + "ملخص النشاط للفترة " + periodLabel + ":\n" + MetricLines(daily);
            }

            // Natural conversational fallback — never errors, never robotic!
            return Pick("fallback", GeneralFallbackReplies);
        }

        // ============================================================
        // Single-char, Symbols, Math Calculator & Follow-up Memory
        // ============================================================

        private static string HandleSingleChar(char ch, DateTime now)
        {
            if (Char.IsDigit(ch))
                return Pick("single_digit", new[] {
                    "وصلني الرقم (" + ch + ")! تحب أحسب لك به عملية أو أبحث عن صنف/فاتورة بهذا الرقم؟",
                    "تمام، كتبت " + ch + ". لو تريد حساباً سريعاً اكتب مثلاً " + ch + " * 100 أو أضف سؤالك."
                });
            if (ch == '؟' || ch == '?')
                return Pick("single_q", new[] { "تفضل، اسألني مباشرة وأنا معك.", "أهلاً! اكتب اللي في بالك وبإذن الله أجيبك." });
            return Pick("single_char", new[] {
                "هلا! وصلني حرف «" + ch + "»، أكمل لي الجملة أو تفضل بما تحتاج.",
                "معك وأسمعك! يبدو إن الرسالة انقطعت عند «" + ch + "» — كمل لي براحتك.",
                "يا مرحباً! أنا جاهز، اكتب ما تريد وأرد عليك فوراً."
            });
        }

        private static string HandleSymbolsOrEmoji(string raw)
        {
            if (raw.Contains("?") || raw.Contains("؟"))
                return Pick("sym_q", new[] { "تفضل بسؤالك، أنا معك.", "أهلاً بك، اكتب استفسارك وسأجيبك مباشرة." });
            if (raw.Contains("😂") || raw.Contains("🤣") || raw.Contains("😄"))
                return Pick("sym_laugh", LaughReplies);
            if (raw.Contains("❤️") || raw.Contains("❤") || raw.Contains("😍") || raw.Contains("🌹"))
                return Pick("sym_love", new[] { "الله يسعدك ويديم المحبة والبركة!", "يا ذوق! أسأل الله لك يوماً جميلاً ورزقاً واسعاً." });
            if (raw.Contains("👍") || raw.Contains("👌") || raw.Contains("🙏"))
                return Pick("sym_ok", UserOkReplies);
            return Pick("sym_any", new[] { "وصلتني رسالتك! كيف أقدر أخدمك الآن؟", "هلا بك، أنا جاهز — تفضل بما تريد." });
        }

        private static string TryEvaluateSimpleMath(string raw)
        {
            var expr = raw.Trim();
            // Convert Arabic digits & Arabic operators
            var sb = new StringBuilder(expr.Length);
            foreach (var ch in expr)
            {
                if (ch >= '\u0660' && ch <= '\u0669') sb.Append((char)('0' + (ch - '\u0660')));
                else if (ch >= '\u06F0' && ch <= '\u06F9') sb.Append((char)('0' + (ch - '\u06F0')));
                else if (ch == '×') sb.Append('*');
                else if (ch == '÷') sb.Append('/');
                else sb.Append(ch);
            }
            var normalized = sb.ToString()
                .Replace("زائد", "+")
                .Replace("ناقص", "-")
                .Replace("قسمه", "/")
                .Replace("قسمة", "/")
                .Replace("مقسوم على", "/")
                .Replace("ضرب", "*")
                .Replace(" في ", " * ")
                .Replace("كم", " ")
                .Replace("يساوي", " ")
                .Replace("=", " ")
                .Replace("?", " ")
                .Replace("؟", " ")
                .Trim();

            if (!Regex.IsMatch(normalized, @"^[\d\.\+\-\*/\(\)\s]+$")) return String.Empty;
            if (!normalized.Any(c => c == '+' || c == '-' || c == '*' || c == '/')) return String.Empty;
            if (!normalized.Any(Char.IsDigit)) return String.Empty;
            try
            {
                var table = new DataTable();
                var value = table.Compute(normalized, String.Empty);
                var number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                if (Double.IsNaN(number) || Double.IsInfinity(number)) return "لا يمكن القسمة على صفر.";
                return "ناتج الحساب: " + number.ToString("N2", CultureInfo.InvariantCulture);
            }
            catch
            {
                return String.Empty;
            }
        }

        private static void SetContext(string topic, string accountId, string productId)
        {
            lock (StateLock)
            {
                _lastTopic = topic ?? String.Empty;
                if (!String.IsNullOrEmpty(accountId)) _lastAccountId = accountId;
                if (!String.IsNullOrEmpty(productId)) _lastProductId = productId;
            }
        }

        private static bool IsFollowUpMoreRequest(List<string> tokens, string text)
        {
            if (tokens.Count > 4) return false;
            return HasAnyExact(tokens, "غيرها", "غيره", "ثانيه", "ثاني", "اخرى", "اخر", "كمان", "زيد", "كمل", "واحده") ||
                   text.Contains("وحده ثانيه") || text.Contains("قصه ثانيه") || text.Contains("نكته ثانيه");
        }

        private static string HandleFollowUpMore(IList<JObject> accounts, IList<JObject> transactions, IList<JObject> products, string currency, DateTime now)
        {
            string topic, accId, prodId;
            lock (StateLock)
            {
                topic = _lastTopic;
                accId = _lastAccountId;
                prodId = _lastProductId;
            }
            if (topic == "story") return Pick("story", StoryPool);
            if (topic == "joke") return Pick("joke", JokeReplies);
            if (topic == "riddle") return Pick("riddle", RiddlePool);
            if (topic == "wisdom") return Pick("wisdom", WisdomPool);
            if (topic == "tip") return Pick("tip", BusinessTipReplies);
            if (topic == "account" && !String.IsNullOrEmpty(accId))
            {
                var acc = accounts.FirstOrDefault(a => String.Equals(S(a, "id"), accId, StringComparison.Ordinal));
                if (acc != null)
                {
                    var bal = ComputeAccountBalance(acc, accId, transactions);
                    var dir = bal < -0.005d ? "عليه لنا" : bal > 0.005d ? "له علينا" : "متزن (صفر)";
                    return "لا زلنا على حساب «" + S(acc, "name") + "»:\n• الرصيد الحالي: " + F(Math.Abs(bal)) + currency + " (" + dir + ")";
                }
            }
            if (topic == "product" && !String.IsNullOrEmpty(prodId))
            {
                var p = products.FirstOrDefault(x => String.Equals(S(x, "id"), prodId, StringComparison.Ordinal));
                if (p != null)
                {
                    var qty = D(p, "quantity");
                    if (Math.Abs(qty) < 0.0001d && p["qty"] != null) qty = D(p, "qty");
                    var price = D(p, "price");
                    if (Math.Abs(price) < 0.0001d && p["salePrice"] != null) price = D(p, "salePrice");
                    return "تفاصيل الصنف «" + S(p, "name") + "»:\n• المتوفر: " + qty.ToString("0.##", CultureInfo.InvariantCulture) + "\n• السعر: " + F(price) + currency;
                }
            }
            return String.Empty;
        }

        // ============================================================
        // Arabic Deep Normalization, Keyboard Adjacency & Splitting
        // ============================================================

        private static string NormalizeDeep(string value)
        {
            if (String.IsNullOrWhiteSpace(value)) return String.Empty;
            var sb = new StringBuilder(value.Length);
            foreach (var ch in value)
            {
                if (ch >= '\u0660' && ch <= '\u0669') { sb.Append((char)('0' + (ch - '\u0660'))); continue; }
                if (ch >= '\u06F0' && ch <= '\u06F9') { sb.Append((char)('0' + (ch - '\u06F0'))); continue; }
                if ((ch >= '\u064B' && ch <= '\u065F') || ch == '\u0670' || ch == '\u0640') continue;
                switch (ch)
                {
                    case 'أ': case 'إ': case 'آ': case 'ٱ': case 'ء': sb.Append('ا'); break;
                    case 'ؤ': sb.Append('و'); break;
                    case 'ئ': case 'ى': case 'ی': sb.Append('ي'); break;
                    case 'ة': sb.Append('ه'); break;
                    default:
                        if (Char.IsLetterOrDigit(ch) || Char.IsWhiteSpace(ch) || ch == '.')
                            sb.Append(Char.ToLowerInvariant(ch));
                        else
                            sb.Append(' ');
                        break;
                }
            }
            return Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
        }

        private static string CollapseRepeats(string text, int maxRepeat)
        {
            if (String.IsNullOrEmpty(text)) return String.Empty;
            var sb = new StringBuilder(text.Length);
            var prev = '\0';
            var count = 0;
            foreach (var ch in text)
            {
                if (ch == prev && Char.IsLetter(ch))
                {
                    count++;
                    if (count <= maxRepeat) sb.Append(ch);
                }
                else
                {
                    prev = ch;
                    count = 1;
                    sb.Append(ch);
                }
            }
            return sb.ToString();
        }

        private static string SegmentGluedWords(string text)
        {
            if (String.IsNullOrWhiteSpace(text)) return String.Empty;
            var parts = text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var output = new List<string>();
            foreach (var rawPart in parts)
            {
                if (rawPart.Length <= 7 || rawPart.Any(Char.IsDigit))
                {
                    output.Add(rawPart);
                    continue;
                }
                var split = TrySplitToken(rawPart);
                if (split.Count > 1) output.AddRange(split);
                else output.Add(rawPart);
            }
            return String.Join(" ", output);
        }

        private static List<string> TrySplitToken(string word)
        {
            var result = new List<string>();
            var remaining = word;
            var guard = 0;
            while (remaining.Length > 0 && guard++ < 8)
            {
                string best = null;
                foreach (var kw in KnownWordsForSplit)
                {
                    if (remaining.StartsWith(kw, StringComparison.Ordinal) && (best == null || kw.Length > best.Length))
                        best = kw;
                }
                if (best != null && remaining.Length > best.Length)
                {
                    result.Add(best);
                    remaining = remaining.Substring(best.Length);
                    if (remaining.StartsWith("و", StringComparison.Ordinal) && remaining.Length > 2)
                        remaining = remaining.Substring(1);
                }
                else
                {
                    result.Add(remaining);
                    break;
                }
            }
            return result;
        }

        private static List<string> Tokenize(string text)
        {
            if (String.IsNullOrWhiteSpace(text)) return new List<string>();
            return text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(t => t.Trim())
                .Where(t => t.Length > 0)
                .ToList();
        }

        private static double EditDistanceWeighted(string a, string b)
        {
            if (a == b) return 0d;
            var n = a.Length;
            var m = b.Length;
            if (n == 0) return m;
            if (m == 0) return n;
            var dp = new double[n + 1, m + 1];
            for (var i = 0; i <= n; i++) dp[i, 0] = i;
            for (var j = 0; j <= m; j++) dp[0, j] = j;
            for (var i = 1; i <= n; i++)
            {
                for (var j = 1; j <= m; j++)
                {
                    double subCost = 0d;
                    if (a[i - 1] != b[j - 1])
                    {
                        string neighbors;
                        subCost = KeyboardNeighbors.TryGetValue(a[i - 1], out neighbors) && neighbors.IndexOf(b[j - 1]) >= 0
                            ? 0.55d : 1.0d;
                    }
                    var best = Math.Min(Math.Min(dp[i - 1, j] + 1d, dp[i, j - 1] + 1d), dp[i - 1, j - 1] + subCost);
                    if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
                        best = Math.Min(best, dp[i - 2, j - 2] + 0.7d);
                    dp[i, j] = best;
                }
            }
            return dp[n, m];
        }

        private static string StripAl(string token)
        {
            if (token.Length > 3 && token.StartsWith("ال", StringComparison.Ordinal)) return token.Substring(2);
            if (token.Length > 4 && token.StartsWith("وال", StringComparison.Ordinal)) return token.Substring(3);
            if (token.Length > 3 && token.StartsWith("و", StringComparison.Ordinal)) return token.Substring(1);
            return token;
        }

        private static bool FuzzyWordMatch(string token, string target)
        {
            var t1 = StripAl(token);
            var t2 = StripAl(target);
            if (t1 == t2) return true;
            if (t1.Length <= 2 || t2.Length <= 2) return t1 == t2;
            var maxLen = Math.Max(t1.Length, t2.Length);
            if (Math.Abs(t1.Length - t2.Length) > 2) return false;
            var dist = EditDistanceWeighted(t1, t2);
            var allowed = maxLen <= 4 ? 1.05d : maxLen <= 7 ? 1.65d : 2.25d;
            return dist <= allowed;
        }

        private static double ScoreIntent(List<string> tokens, string fullText, string[] keywords)
        {
            double best = 0d;
            foreach (var rawKw in keywords)
            {
                var kw = CollapseRepeats(NormalizeDeep(rawKw), 1);
                if (kw.Length == 0) continue;
                if (kw.Contains(" "))
                {
                    if (fullText.Contains(kw)) return 2.0d;
                    var kwParts = kw.Split(' ');
                    var matched = kwParts.Count(p => tokens.Any(t => FuzzyWordMatch(t, p)));
                    if (matched == kwParts.Length) best = Math.Max(best, 1.8d);
                    continue;
                }
                foreach (var t in tokens)
                {
                    if (StripAl(t) == StripAl(kw)) return 1.5d;
                    if (FuzzyWordMatch(t, kw)) best = Math.Max(best, 1.0d);
                }
            }
            return best;
        }

        private static bool HasAnyExact(List<string> tokens, params string[] words)
        {
            return words.Any(w => tokens.Any(t => FuzzyWordMatch(t, CollapseRepeats(NormalizeDeep(w), 1))));
        }

        private static bool HasAmountToken(string text)
        {
            return Regex.IsMatch(text ?? String.Empty, @"\b\d+(?:\.\d+)?\b");
        }

        private struct PeriodInfo
        {
            public DateTime From;
            public DateTime To;
            public string Label;
        }

        private static PeriodInfo DetectPeriod(List<string> tokens, string text, DateTime today)
        {
            if (HasAnyExact(tokens, "امس", "البارحه", "امبارح"))
            {
                var y = today.AddDays(-1);
                return new PeriodInfo { From = y, To = y, Label = "أمس " + y.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
            }
            if (HasAnyExact(tokens, "اليوم", "النهارده", "هاليوم", "يوميه", "اليوميه"))
            {
                return new PeriodInfo { From = today, To = today, Label = "اليوم " + today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
            }
            if (HasAnyExact(tokens, "اسبوع", "الاسبوع", "هالاسبوع") || text.Contains("7 ايام") || text.Contains("سبعه ايام"))
            {
                var f = today.AddDays(-6);
                return new PeriodInfo { From = f, To = today, Label = "آخر 7 أيام (" + f.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " إلى " + today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ")" };
            }
            if (HasAnyExact(tokens, "سنه", "السنه", "عام", "العام", "سنوي"))
            {
                var f = new DateTime(today.Year, 1, 1);
                return new PeriodInfo { From = f, To = today, Label = "من بداية السنة " + f.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " إلى " + today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
            }
            if (HasAnyExact(tokens, "الكل", "كامل", "جميع") && text.Contains("بداي"))
            {
                return new PeriodInfo { From = new DateTime(2000, 1, 1), To = today, Label = "منذ البداية حتى " + today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
            }
            var monthStart = new DateTime(today.Year, today.Month, 1);
            return new PeriodInfo { From = monthStart, To = today, Label = "من بداية الفترة " + monthStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " إلى " + today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        }

        // ============================================================
        // Fuzzy Entity Lookup (Accounts, Products, Action Preview)
        // ============================================================

        private static string TryAnswerAccountLookup(List<string> tokens, string fullText, IList<JObject> accounts, IList<JObject> transactions, string currency, bool strict = false)
        {
            if (accounts == null || accounts.Count == 0) return String.Empty;
            var stopWords = new HashSet<string>(StringComparer.Ordinal) {
                "كم", "رصيد", "حساب", "كشف", "على", "عليه", "له", "عند", "ما", "هو", "هل", "اعطني", "ورني", "طلع", "ابغى", "اريد", "اسم", "باقي", "دين", "من"
            };
            var queryTokens = tokens.Where(t => !stopWords.Contains(StripAl(t)) && t.Length >= 2).ToList();
            if (queryTokens.Count == 0) return String.Empty;

            var scored = new List<Tuple<JObject, double>>();
            foreach (var acc in accounts)
            {
                var name = CollapseRepeats(NormalizeDeep(S(acc, "name")), 1);
                if (name.Length < 2) continue;
                var nameTokens = Tokenize(name);
                double score = 0d;
                if (fullText.Contains(name)) score += 5d;
                foreach (var qt in queryTokens)
                {
                    if (nameTokens.Any(nt => StripAl(nt) == StripAl(qt))) score += 2.2d;
                    else if (nameTokens.Any(nt => FuzzyWordMatch(qt, nt))) score += 1.2d;
                }
                if (score >= (strict ? 2.2d : 1.2d))
                    scored.Add(Tuple.Create(acc, score));
            }
            if (scored.Count == 0) return String.Empty;

            var top = scored.OrderByDescending(x => x.Item2).Take(4).ToList();
            SetContext("account", S(top[0].Item1, "id"), String.Empty);
            var sb = new StringBuilder();
            sb.AppendLine(top.Count == 1 ? "وجدت الحساب المطلوب:" : "وجدت أكثر من حساب مطابق (تأكد من الاسم الصحيح):");
            foreach (var item in top)
            {
                var acc = item.Item1;
                var accId = S(acc, "id");
                var name = S(acc, "name");
                var bal = ComputeAccountBalance(acc, accId, transactions);
                var dir = bal < -0.005d ? "عليه لنا" : bal > 0.005d ? "له علينا" : "متزن (صفر)";
                sb.AppendLine("• " + name + " — " + F(Math.Abs(bal)) + currency + " (" + dir + ")");
            }
            return sb.ToString().TrimEnd();
        }

        private static double ComputeAccountBalance(JObject acc, string accId, IList<JObject> transactions)
        {
            var bal = D(acc, "openingBalance");
            if (Math.Abs(bal) < 0.0001d) bal = D(acc, "balance");
            if (transactions == null || String.IsNullOrEmpty(accId)) return bal;
            var txList = transactions.Where(t => Active(t) && String.Equals(S(t, "accountId"), accId, StringComparison.Ordinal)).ToList();
            if (txList.Count == 0) return bal;
            double running = D(acc, "openingBalance");
            foreach (var tx in txList)
            {
                var type = S(tx, "type").ToLowerInvariant();
                var amt = D(tx, "amount");
                if (type == "debit" || type == "out" || type == "sale" || type == "invoice") running -= amt;
                else if (type == "credit" || type == "in" || type == "payment" || type == "receipt") running += amt;
            }
            return running;
        }

        private static string TryAnswerProductLookup(List<string> tokens, string fullText, IList<JObject> products, string currency, bool strict = false)
        {
            if (products == null || products.Count == 0) return String.Empty;
            var stopWords = new HashSet<string>(StringComparer.Ordinal) {
                "كم", "سعر", "قيمه", "بكم", "متوفر", "موجود", "في", "من", "باقي", "مخزون", "صنف", "منتج", "كود", "باركود", "هل", "عندنا", "اعطني", "ورني"
            };
            var queryTokens = tokens.Where(t => !stopWords.Contains(StripAl(t)) && t.Length >= 2).ToList();
            if (queryTokens.Count == 0) return String.Empty;

            var scored = new List<Tuple<JObject, double>>();
            foreach (var p in products)
            {
                var name = CollapseRepeats(NormalizeDeep(S(p, "name")), 1);
                var barcode = NormalizeDeep(S(p, "barcode"));
                var code = NormalizeDeep(S(p, "code"));
                double score = 0d;
                if (name.Length >= 2 && fullText.Contains(name)) score += 5d;
                if (barcode.Length >= 3 && fullText.Contains(barcode)) score += 6d;
                if (code.Length >= 2 && tokens.Any(t => t == code)) score += 4d;
                var nameTokens = Tokenize(name);
                foreach (var qt in queryTokens)
                {
                    if (nameTokens.Any(nt => StripAl(nt) == StripAl(qt))) score += 2.2d;
                    else if (nameTokens.Any(nt => FuzzyWordMatch(qt, nt))) score += 1.2d;
                }
                if (score >= (strict ? 2.2d : 1.2d))
                    scored.Add(Tuple.Create(p, score));
            }
            if (scored.Count == 0) return String.Empty;

            var top = scored.OrderByDescending(x => x.Item2).Take(6).ToList();
            SetContext("product", String.Empty, S(top[0].Item1, "id"));
            var sb = new StringBuilder();
            sb.AppendLine(top.Count == 1 ? "بيانات الصنف المطلوب:" : "الأصناف المطابقة:");
            foreach (var item in top)
            {
                var p = item.Item1;
                var name = S(p, "name");
                var qty = D(p, "quantity");
                if (Math.Abs(qty) < 0.0001d && p["qty"] != null) qty = D(p, "qty");
                var price = D(p, "price");
                if (Math.Abs(price) < 0.0001d && p["salePrice"] != null) price = D(p, "salePrice");
                sb.AppendLine("• " + name + " | المتوفر: " + qty.ToString("0.##", CultureInfo.InvariantCulture) + " | السعر: " + F(price) + currency);
            }
            return sb.ToString().TrimEnd();
        }

        private static string TryBuildActionPreview(string text, IList<JObject> accounts, string currency)
        {
            var m = Regex.Match(text, @"\b(\d+(?:\.\d+)?)\b");
            if (!m.Success) return String.Empty;
            var amount = m.Groups[1].Value;
            var isReceipt = text.Contains("قبض") || text.Contains("استلم") || text.Contains("دخل") || text.Contains("ورد");
            var isPayment = text.Contains("صرف") || text.Contains("دفع") || text.Contains("سدد") || text.Contains("خرج");
            var isInvoice = text.Contains("فاتور") || text.Contains("بيع") || text.Contains("شراء");
            var opType = isReceipt ? "سند قبض" : isPayment ? "سند صرف" : isInvoice ? "فاتورة" : "عملية مالية";

            var matchedAcc = accounts.FirstOrDefault(a =>
            {
                var n = CollapseRepeats(NormalizeDeep(S(a, "name")), 1);
                return n.Length >= 2 && text.Contains(n);
            });
            var accLabel = matchedAcc != null ? S(matchedAcc, "name") : "غير محدد بعد";
            return "فهمت أنك تريد تسجيل: " + opType + "\n" +
                "• الحساب: " + accLabel + "\n" +
                "• المبلغ: " + amount + currency + "\n\n" +
                "حرصاً على دقة حساباتك، افتح شاشة «" +
                (isInvoice ? "الفواتير" : "اليومية / السندات") + "» لتأكيد البيانات وحفظها بأمان.";
        }

        // ============================================================
        // Greeting, Time & Help Builders
        // ============================================================

        private static string BuildSmartGreeting(DateTime now)
        {
            var h = now.Hour;
            if (h >= 5 && h < 12) return Pick("greet_am", GreetingRepliesMorning);
            if (h >= 12 && h < 18) return Pick("greet_pm", GreetingRepliesAfternoon);
            return Pick("greet_night", GreetingRepliesEvening);
        }

        private static string BuildShortGreetingPrefix(DateTime now)
        {
            var h = now.Hour;
            if (h >= 5 && h < 12) return Pick("pfx_am", new[] { "صباح الخير!", "يا هلا وصباح النور!", "أهلاً بك، صباحك مبارك!" });
            if (h >= 12 && h < 18) return Pick("pfx_pm", new[] { "أهلاً وسهلاً!", "يا هلا، حياك الله!", "مرحباً بك!" });
            return Pick("pfx_nt", new[] { "مساء الخير!", "يا هلا ومساء النور!", "أهلاً بك، مساؤك طيب!" });
        }

        private static string BuildTimeHint(DateTime now, bool isMorning)
        {
            if (isMorning && now.Hour >= 17) return "\n(على فكرة وقت الجهاز الآن مساءً " + now.ToString("HH:mm", CultureInfo.InvariantCulture) + " 😄)";
            if (!isMorning && now.Hour >= 5 && now.Hour < 11) return "\n(على فكرة وقت الجهاز الآن صباحاً " + now.ToString("HH:mm", CultureInfo.InvariantCulture) + " 😄)";
            return String.Empty;
        }

        private static string FormatDateTimeAnswer(DateTime now)
        {
            var dayNames = new[] { "الأحد", "الإثنين", "الثلاثاء", "الأربعاء", "الخميس", "الجمعة", "السبت" };
            var day = dayNames[(int)now.DayOfWeek];
            return "الوقت حسب ساعة جهازك الآن:\n" +
                "• اليوم: " + day + "\n" +
                "• التاريخ: " + now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "\n" +
                "• الساعة: " + now.ToString("hh:mm tt", CultureInfo.InvariantCulture);
        }

        private static string BuildHelpMessage()
        {
            return "أقدر أساعدك فوراً محلياً بدون نت (ومع الإنترنت يتصل تلقائياً بالذكاء الاصطناعي الحقيقي للمواضيع الحرة):\n" +
                "اسألني عن المبيعات، الأرباح، المصروفات، المشتريات، الديون، المخزون، السيولة، رصيد أي عميل، سعر أي صنف، أو حتى حساب رياضي سريع أو قصة أو حكمة أو لغز.";
        }

        private static string BuildCommandSafetyGuide(string raw)
        {
            return "فهمت طلبك: «" + raw + "».\nلحماية حساباتك، الحفظ الفعلي للعمليات المالية يتم من شاشة الفواتير أو اليومية بعد مراجعتك.";
        }

        private static string Pick(string key, string[] options)
        {
            if (options == null || options.Length == 0) return String.Empty;
            if (options.Length == 1) return options[0];
            lock (StateLock)
            {
                int last;
                if (!LastReplyIndex.TryGetValue(key, out last)) last = -1;
                var next = Rng.Next(options.Length);
                if (next == last) next = (next + 1 + Rng.Next(options.Length - 1)) % options.Length;
                LastReplyIndex[key] = next;
                return options[next];
            }
        }

        // ============================================================
        // Vast Keyword & Synonym Banks
        // ============================================================

        private static readonly string[] GreetingKeywords = {
            "السلام عليكم", "سلام عليكم", "سلام", "سلاام", "مرحبا", "مرحبتين", "مراحب",
            "اهلا", "اهلين", "هلا", "هلا والله", "يا هلا", "هلو", "هاي", "حياك", "حيا الله",
            "منور", "يا غالي", "يا طيب", "يا مدير", "يا اخي", "اصبح", "الو", "hi", "hello", "hey"
        };
        private static readonly string[] MorningKeywords = { "صباح الخير", "صباح النور", "صباح الورد", "صباحو", "صبحك الله", "صباح" };
        private static readonly string[] EveningKeywords = { "مساء الخير", "مساء النور", "مساء الورد", "مساك الله", "مسا الخير", "مساء" };
        private static readonly string[] HowAreYouKeywords = {
            "كيف حالك", "كيفك", "كيف الحال", "شخبارك", "اخبارك", "وش اخبارك", "ايش اخبارك",
            "عامل ايه", "ازيك", "كيف امورك", "كيف صحتك", "عساك بخير", "بخير", "مبسوط"
        };
        private static readonly string[] ThanksKeywords = {
            "شكرا", "اشكرك", "مشكور", "يعطيك العافيه", "الله يعافيك", "تسلم", "يسلمو",
            "جزاك الله", "الله يجزيك خير", "بارك الله", "ما قصرت", "رحم الله والديك", "ثانكس", "thanks"
        };
        private static readonly string[] FarewellKeywords = {
            "مع السلامه", "في امان الله", "تصبح على خير", "باي", "الى اللقاء", "اشوفك لاحقا",
            "نشوفك", "بروح", "طالع", "سلامتك", "الله معك", "استودعك الله", "bye"
        };
        private static readonly string[] IdentityKeywords = {
            "من انت", "ايش اسمك", "وش اسمك", "عرف بنفسك", "مين انت", "انت بوت", "انت ذكاء", "انت حقيقي", "جيمناي"
        };
        private static readonly string[] HelpKeywords = {
            "مساعده", "ساعدني", "اوامر", "وش تقدر", "ايش تقدر", "كيف استخدمك", "علمني", "دليل", "خيارات", "شرح", "help"
        };
        private static readonly string[] PraiseKeywords = {
            "ممتاز", "رائع", "كفو", "حلو", "جميل", "رهيب", "مبدع", "بطل", "شاطر", "ذكي", "اسطوره", "عظيم", "خرافي"
        };
        private static readonly string[] ApologyKeywords = {
            "اسف", "اعتذر", "معليش", "سامحني", "غلطت", "خطا مني", "العفو", "sorry"
        };
        private static readonly string[] UserOkKeywords = {
            "الحمد لله", "تمام التمام", "تمام", "كويس", "ماشي الحال", "طيب", "اوك", "ok", "yes", "نعم", "ايوه", "ايه"
        };
        private static readonly string[] TestKeywords = {
            "تجربه", "اختبار", "تست", "شغال", "موجود", "تسمعني", "test", "ping"
        };
        private static readonly string[] ComplaintKeywords = {
            "ما فهمت", "خربان", "مزعج", "مش راضي", "بطيء", "صعب", "مو شغال"
        };
        private static readonly string[] DuaKeywords = {
            "دعاء", "ادعي", "الله يوفق", "بالتوفيق", "الله يرزق", "رزق", "بركه", "امين"
        };
        private static readonly string[] TipKeywords = {
            "نصيحه", "نصائح", "تطوير", "كيف ازيد", "فكره", "تسويق", "زياده المبيعات", "كيف اكسب"
        };
        private static readonly string[] JokeKeywords = {
            "نكته", "نكت", "ضحكني", "اضحك", "فرفش", "طرفه", "مضحك"
        };
        private static readonly string[] StoryKeywords = {
            "قصه", "قصص", "حكايه", "حكايات", "احكي", "احكيلي", "اقرا لي", "روايه", "سالفه", "قصه قصيره"
        };
        private static readonly string[] WisdomKeywords = {
            "حكمه", "حكم", "مثل", "امثال", "مقوله", "اقوال", "عبره", "موعظه"
        };
        private static readonly string[] RiddleKeywords = {
            "لغز", "الغاز", "فزوره", "فوازير", "حزوره", "تحدي", "سؤال ذكاء"
        };
        private static readonly string[] TimeKeywords = {
            "كم الساعه", "الساعه كم", "الوقت", "التاريخ", "تاريخ اليوم", "اليوم ايش", "وش اليوم"
        };
        private static readonly string[] MoodTiredKeywords = { "تعبان", "مرهق", "نعسان", "دايخ", "تعب", "ابغى انام", "بنام" };
        private static readonly string[] MoodBoredKeywords = { "ملل", "طفشان", "زهقان", "ضايق", "مطفش" };
        private static readonly string[] MoodHappyKeywords = { "فرحان", "سعيد", "مستانس", "وناسه", "الحمدلله بخير" };
        private static readonly string[] MoodSadKeywords = { "حزين", "زعلان", "مهموم", "مكتئب", "متضايق", "مشكله" };
        private static readonly string[] FoodDrinkKeywords = { "قهوه", "شاي", "فطور", "غداء", "عشاء", "جوعان", "اكل", "قوت", "ماء" };
        private static readonly string[] FridayKeywords = { "جمعه مباركه", "يوم الجمعه", "عيد مبارك", "كل عام وانت بخير", "رمضان" };
        private static readonly string[] LaughKeywords = { "ههه", "هع", "لوول", "lol", "haha" };

        private static readonly string[] ProfitKeywords = {
            "ربح", "ارباح", "الارباح", "الربح", "خساره", "خسائر", "مكسب", "مكاسب", "مجمل", "صافي الربح", "فايده", "فائده", "ربحنا", "كسبنا", "دخل"
        };
        private static readonly string[] SalesKeywords = {
            "مبيعات", "المبيعات", "البيع", "بيع", "بعت", "بعنا", "فواتير", "الفواتير", "ايراد", "ايرادات", "مبيع"
        };
        private static readonly string[] PurchasesKeywords = {
            "مشتريات", "المشتريات", "شراء", "اشتريت", "اشترينا", "موردين", "الموردين", "توريد", "بضاعه مشتراه"
        };
        private static readonly string[] DebtsKeywords = {
            "دين", "ديون", "مديون", "مديونيه", "مستحقات", "ذمم", "عملاء", "العملاء", "زبائن", "متاخرات", "عليهم", "لنا", "باقي لنا"
        };
        private static readonly string[] LowStockKeywords = {
            "ناقص", "نقص", "النواقص", "المخزون", "المخزن", "نفد", "نفذ", "خلص", "منتهي", "قريب يخلص", "الحد الادنى", "كميات قليله"
        };
        private static readonly string[] ExpensesKeywords = {
            "مصروف", "مصروفات", "المصروفات", "مصاريف", "المصاريف", "صرف", "صرفت", "صرفنا", "نفقات", "ايجار", "كهرباء", "رواتب"
        };
        private static readonly string[] LiquidityKeywords = {
            "سيوله", "السيوله", "الصندوق", "صندوق", "خزينه", "كاش", "البنك", "بنك", "المحفظه", "محفظه", "كريمي", "جوالي", "نقديه", "نقد", "فلوس"
        };
        private static readonly string[] TopProductsKeywords = {
            "اكثر صنف", "الاكثر مبيعا", "اعلى مبيع", "افضل منتج", "افضل صنف", "المنتجات", "اداء المنتجات"
        };
        private static readonly string[] ServiceKeywords = {
            "برمجه", "البرمجه", "صيانه", "الصيانه", "طباعه", "الطباعه", "تصوير", "التصوير", "اوراق", "خدمات", "طلبات التسليم"
        };
        private static readonly string[] SummaryKeywords = {
            "ملخص", "تقرير", "اغلاق", "اقفال", "جرد", "وضع المحل", "كيف الشغل", "احصائيات", "تقييم", "حاله المحل"
        };
        private static readonly string[] AccountQueryKeywords = {
            "رصيد", "كشف حساب", "كشف", "حساب", "كم عليه", "كم على", "كم له", "كم عند"
        };
        private static readonly string[] ProductQueryKeywords = {
            "سعر", "بكم", "متوفر", "موجود", "كميه صنف", "باركود", "كود"
        };
        private static readonly string[] CommandActionKeywords = {
            "سجل", "اضف", "انشئ", "سند قبض", "سند صرف", "فاتوره جديده", "قيد", "عدل", "احذف"
        };

        // ============================================================
        // Varied Human-Like Response Pools (Stories, Wisdom, Riddles, Chat)
        // ============================================================

        private static readonly string[] EmptyPrompts = {
            "تفضل، اكتب سؤالك أو تحيتك وأنا معك.",
            "أهلاً! وش حاب تتكلم فيه أو تستفسر عنه اليوم؟",
            "أنا جاهز — اكتب براحتك."
        };

        private static readonly string[] GreetingRepliesMorning = {
            "وعليكم السلام ورحمة الله! صباح الخير والبركة، كيف أقدر أخدمك اليوم؟",
            "صباح النور والسرور يا غالي! يومك مليء بالرزق والتوفيق.",
            "يا هلا ومرحبا، صباحك طيب! تفضل بما تحتاج.",
            "أهلاً وسهلاً فيك هالصباح! أنا معك وجاهز لأي سؤال.",
            "حياك الله وصباحك رزق حلال! أخبار الشغل اليوم؟"
        };

        private static readonly string[] GreetingRepliesAfternoon = {
            "وعليكم السلام ورحمة الله وبركاته! أهلاً وسهلاً، كيف أقدر أساعدك الآن؟",
            "يا هلا ومرحباً! الله يعطيك العافية على شغلك.",
            "أهلاً بك يا طيب! جاهز فوراً لأي سؤال أو سالفة.",
            "حياك الله! أنا شغال وسريع وموجود معك.",
            "هلا والله! منور البرنامج، تفضل."
        };

        private static readonly string[] GreetingRepliesEvening = {
            "وعليكم السلام ورحمة الله! مساء الخير والنور، الله يعطيك العافية على تعب اليوم.",
            "مساء الورد والسرور! وش أخبار اليوم معك؟",
            "يا هلا ومساء الخير! جاهز أساعدك قبل تقفيل اليوم.",
            "حياك الله في هالمساء الطيب! تفضل."
        };

        private static readonly string[] MorningReplies = {
            "صباح النور والبركة! الله يرزقك اليوم رزقاً واسعاً طيباً.",
            "صباح الخير يا غالي! بداية يوم موفّقة إن شاء الله.",
            "صباح الورد! يسعد صباحك وكل أوقاتك."
        };

        private static readonly string[] EveningReplies = {
            "مساء النور والسرور! الله يعطيك العافية ويبارك في رزقك.",
            "مساء الخير يا طيب! مساؤك هادئ ومبارك.",
            "يا هلا، مساء الفل! تفضل."
        };

        private static readonly string[] GreetingAndHowReplies = {
            "وعليكم السلام وأهلاً بك! أنا بخير والحمد لله وجاهز أساعدك. أنت كيف حالك اليوم؟",
            "يا هلا والله! أموري تمام التمام. طمني عنك وكيف الشغل؟",
            "مرحباً! بألف خير والحمد لله، وبخدمتك دائماً."
        };

        private static readonly string[] HowAreYouReplies = {
            "الحمد لله بألف خير وجاهز أخدمك! أنت كيف حالك؟",
            "تمام التمام والحمد لله! وش أخبارك أنت؟",
            "بخير وعافية، تسأل عنك العافية! تفضل بما تحتاج."
        };

        private static readonly string[] ThanksReplies = {
            "العفو يا غالي، هذا واجبي! إذا احتجت أي شيء ثاني أنا هنا.",
            "تسلم لي، الله يبارك فيك ويوفقك في شغلك!",
            "لا شكر على واجب! دايماً بخدمتك."
        };

        private static readonly string[] FarewellReplies = {
            "في أمان الله! الله يبارك في يومك ورزقك، وأشوفك على خير.",
            "مع السلامة يا طيب! الله يحفظك.",
            "الله معك! في أي وقت ترجع تلاقيني جاهز."
        };

        private static readonly string[] IdentityReplies = {
            "أنا المساعد الذكي داخل برنامج محاسب الراشدي. أعمل معك محلياً بدون نت لأي استعلام محاسبي أو محادثة يومية، وعند توفر الإنترنت ومفتاح API أتصل تلقائياً بالذكاء الاصطناعي الحقيقي للأسئلة المفتوحة.",
            "مساعدك المدمج في الراشدي! جاهز لحساباتك ومبيعاتك وكذلك للقصص والنصائح والمحادثة السريعة."
        };

        private static readonly string[] PraiseReplies = {
            "تسلم على كلامك الطيب! وهذا كله بفضل ترتيبك وذوقك.",
            "من ذوقك يا غالي! إن شاء الله أكون دايماً عند حسن ظنك.",
            "الله يرفع قدرك! يسعدني إنك مرتاح."
        };

        private static readonly string[] ApologyReplies = {
            "ولا يهمك أبداً! خذ راحتك وأعد السؤال بأي صياغة تعجبك.",
            "عادي جداً، ما صار إلا الخير!",
            "معذور يا طيب، حتى لو فيه أخطاء إملائية أفهم عليك إن شاء الله."
        };

        private static readonly string[] UserOkReplies = {
            "دوم إن شاء الله! أنا معك لو احتجت أي شيء.",
            "ممتاز! تفضل إذا عندك سؤال جديد.",
            "الله يديم الخير!"
        };

        private static readonly string[] TestReplies = {
            "نعم، شغال وسريع وموجود معك!",
            "أسمعك وأقرأ رسالتك بوضوح، جاهز.",
            "100% شغال — تفضل."
        };

        private static readonly string[] ComplaintReplies = {
            "حقك عليّ! قل لي اللي تحتاجه باختصار وأساعدك مباشرة.",
            "ولا تتضايق، خلينا نحلها ببساطة — وش المطلوب بالضبط؟"
        };

        private static readonly string[] DuaReplies = {
            "اللهم آمين! أسأل الله أن يرزقك من واسع فضله ويبارك لك في مالك وأهلك وتجارتك.",
            "الله يفتح لك أبواب الرزق الحلال ويوفقك لكل خير، آمين يا رب."
        };

        private static readonly string[] FridayReplies = {
            "جمعة مباركة عليك وعلى أهلك! لا تنسَ قراءة سورة الكهف والصلاة على النبي ﷺ.",
            "كل عام وأنت بخير وصحة وعافية، الله يجعل أيامك كلها بركة وفرح!"
        };

        private static readonly string[] LaughReplies = {
            "دوم الضحكة يا رب! 😄",
            "الله يسعدك دايماً! 😂",
            "الابتسامة رزق، خلك دايماً بهالروح الحلوة! 😄"
        };

        private static readonly string[] TiredReplies = {
            "الله يعطيك العافية يا بطل! خذ لك استراحة قصيرة وكوب ماء، الشغل لاحقين عليه.",
            "تعبك اليوم بإذن الله نتيجة طيبة بكرة. لو تقدر ترتاح شوية يكون أحسن."
        };

        private static readonly string[] BoredReplies = {
            "ولا تطفش وأنا موجود! خذ لك هذه النكتة على الطاير:",
            "خلينا نغيّر الجو شوية بهذه الطرفة:"
        };

        private static readonly string[] HappyReplies = {
            "يا سلام! الله يديم الفرح والسعادة عليك دايماً.",
            "أخبار حلوة! عسى أيامك كلها تفاؤل ونجاح."
        };

        private static readonly string[] SadReplies = {
            "هون عليك يا غالي، ما بعد الضيق إلا الفرج. الله يشرح صدرك ويسهّل أمرك.",
            "كلنا تمر علينا أيام ثقيلة، لكن بإذن الله تمر وتتحسن الأمور. الله معك."
        };

        private static readonly string[] FoodDrinkReplies = {
            "بالعافية عليك مقدماً! كوب شاي أو قهوة مضبوط يعدّل المزاج للشغل.",
            "لا تنسَ أكلك وشرب الماء وسط زحمة الشغل — صحتك أهم من أي فاتورة!"
        };

        private static readonly string[] BusinessTipReplies = {
            "نصيحة عملية: راجع تقرير «الأصناف الناقصة» مرتين أسبوعياً؛ توفّر الأصناف المطلوبة باستمرار يحافظ على عملائك.",
            "نصيحة مالية: افصل مصروفاتك الشخصية عن صندوق المحل وسجّل كل صرف صغير؛ تراكمه هو أكبر سبب لاختفاء الربح.",
            "نصيحة تحصيل: راجع الديون كل خميس وأرسل تذكيراً لطيفاً عبر واتساب؛ التذكير المبكر يرفع نسبة التحصيل كثيراً.",
            "نصيحة مخزون: الأصناف الراكدة تحبس سيولتك؛ سوّ لها عرضاً خفيفاً لتحوّلها إلى كاش يتحرك."
        };

        private static readonly string[] JokeReplies = {
            "محاسب دخل مطعم، لما جابوا له الفاتورة قعد يدقق فيها وقال: الخصم عندي مو مطابق للنظام! 😄",
            "سألوا تاجر: إيش سر نجاحك؟ قال: أكتب كل ريال يدخل، وكل نصف ريال يخرج! 😄",
            "العميل يقول: سجلها عليّ بكرة أجيبها… والمحاسب يبتسم وهو يعرف إنها بتتحول لحساب «الديون الصابرة»! 😄",
            "واحد سأل صديقه: ليش شايل آلة حاسبة للحديقة؟ قال: عشان لو انقسمت الآراء أحسبها صح! 😄"
        };

        private static readonly string[] StoryPool = {
            "قصة التاجر الأمين:\nكان هناك تاجر قماش يبيع بصدق ولا يخفي عيباً في بضاعته. ذات يوم باع أحد موظفيه ثوباً فيه عيب بسيط دون أن يخبر المشتري. فلما علم التاجر، غضب وركب دابته وبحث عن المشتري يوماً كاملاً حتى وجده، فردّ له ماله وأبدله بثوب سليم. فذاعت سمعته في المدينة وصار الناس يثقون به وحده، فتضاعف رزقه أضعافاً.\nالعبرة: الثقة رأس مال لا يُشترى.",
            "قصة الدرهم الضائع:\nأمسك حكيم بورقة نقدية جديدة وسأل الناس: من يريدها؟ فرفع الجميع أيديهم. ثم جعدها بيده وداس عليها بالتراب وسأل مجدداً: ومن يريدها الآن؟ فبقيت الأيدي مرفوعة! فقال لهم: مهما تعرّضتم لمواقف صعبة أو خسائر، قيمتكم الحقيقية لا تقل أبداً لمن يعرف معدنكم.\nالعبرة: الخسارة المؤقتة لا تُنقص من قيمتك.",
            "قصة الوعاء المشقوق:\nكان رجل ينقل الماء من النهر في وعاءين، أحدهما سليم والآخر فيه شق صغير يسرب الماء طوال الطريق. شعر الوعاء المشقوق بالحزن لأنه يصل بنصف حمولة فقط، لكن الرجل ابتسم وأشار إلى جانب الطريق: انظر إلى الزهور الجميلة التي نبتت على جهتك وحدك لأنك كنت تسقيها كل يوم دون أن تشعر!\nالعبرة: ما تظنه نقصاً قد يكون سبب خير لا تراه.",
            "قصة السؤال الذكي:\nدخل شاب يبحث عن عمل عند تاجر كبير، فسأله التاجر: إذا أخطأ عميل وأعطاك ضعف المبلغ ماذا تفعل؟ أجاب الشاب: أعيد له الزيادة فوراً أمامه وأتأكد أن الفاتورة واضحة. فابتسم التاجر وقال: الآن أنت مسؤول الصندوق عندي. العبرة: الأمانة في الصغير تفتح لك باب الكبير.",
            "قصة الخياط والقيصر:\nطلب حاكم من خياط أن يصنع له رداءً فاخراً وأعطاه قطعة قماش صغيرة لا تكفي. لم يجادله الخياط بل أخذها وبدأ العمل، وحين عاد الحاكم سأله: كيف كفتك؟ قال: صنعت منها أفضل ما يناسب ما أعطيتني، وسألت الله البركة، فكان الرضا أجمل من الحجم. العبرة: أتقن عملك بما بين يديك الآن.",
            "قصة التلميذ والساعة:\nكان تلميذ يؤجل كل مهمة إلى الغد. فأعطاه معلمه ساعة رملية وقال له: لا أنصحك بالكثير، فقط انظر إلى كل حبة رمل تسقط؛ كل لحظة تمر لا تعود، أما ما تنجزه اليوم فهو الذي سيبقى معك غداً. العبرة: الإنجاز الصغير اليوم أفضل من الخطة الكبيرة المؤجلة."
        };

        private static readonly string[] WisdomPool = {
            "حكمة: الرزق الحلال قليلُه مبارك، والمال الحرام كثيرُه زائل.",
            "مثل عربي: «على قدر أهل العزم تأتي العزائم» — كل مشروع كبير بدأ بخطوة صغيرة ثابتة.",
            "حكمة تجارية: البيع مرة واحدة مهارة، لكن رجوع العميل لك مرة ثانية هو سر النجاح الحقيقي.",
            "مثل يمني أصيل: «من صدق الله صدقه» — النية الصافية والعمل المتقن يفتحان كل باب مغلق.",
            "حكمة: لا تحسب ربحك قبل أن تحسب كل مصروفاتك، ولا تعدّ ديناً لم يدخل صندوقك بعد.",
            "حكمة: الصبر في بدايات التجارة يثمر ثباتاً في قمتها."
        };

        private static readonly string[] RiddlePool = {
            "لغز: شيء كلما أخذت منه كَبُر، وكلما أضفت إليه صَغُر… ما هو؟\nالجواب: الحفرة! 😄",
            "لغز: ما هو الشيء الذي يمشي ويقف وليس له أرجل؟\nالجواب: الساعة! ⏰",
            "لغز: له أوراق وما هو بنبات، وله جلد وما هو بحيوان، ويعلم وما هو بإنسان… ما هو؟\nالجواب: الكتاب! 📚",
            "لغز: ما هو الشيء الذي لا ينكسر إلا إذا نطقت باسمه؟\nالجواب: الصمت! 🤫",
            "لغز: يكتب ولا يقرأ، فمن هو؟\nالجواب: القلم! ✍️"
        };

        private static readonly string[] ProfitIntros = { "هذا تحليل الأرباح والخسائر", "إليك صافي الأرباح والخسائر", "حسبت لك نتيجة الأرباح والخسائر" };
        private static readonly string[] SalesIntros = { "ملخص المبيعات", "إليك أرقام المبيعات", "هذا تقرير المبيعات" };
        private static readonly string[] PurchasesIntros = { "ملخص المشتريات", "إليك تقرير المشتريات", "هذا بيان المشتريات" };
        private static readonly string[] ExpensesIntros = { "تحليل المصروفات", "إليك تفاصيل المصروفات", "هذا ملخص المصروفات" };

        private static readonly string[] GeneralFallbackReplies = {
            "أسمعك وأفهم عليك! حالياً أعمل محلياً بدون اتصال إنترنت، لكن يمكنك سؤالي عن أي رقم في محلك أو طلب قصة أو حكمة أو حساب رياضي سريع.",
            "رسالتك وصلت بوضوح! لو أردت محادثة حرة في أي موضوع خارج بيانات المحل، أضف مفتاح API مجاني (Groq أو Gemini) في الإعدادات وسأجيبك مباشرة عبر الإنترنت.",
            "أنا معك وجاهز دايماً! جرب صياغة سؤالك بشكل مباشر وسأحاول أخدمك بأفضل شكل ممكن."
        };

        // ============================================================
        // Existing Report Engine Bridges (signatures preserved!)
        // ============================================================

        private static ReportResult Build(string key, string from, string to, IList<JObject> accounts, IList<JObject> transactions, IList<JObject> invoices, IList<JObject> products, IList<JObject> movements, IList<JObject> services, IList<JObject> printing, JObject store, IEnumerable<JObject> dailyClosings)
        { return ReportsEngine.Build(key, from, to, accounts, transactions, invoices, products, movements, services, printing, store, dailyClosings); }
        private static double FindMetric(ReportResult result, string label)
        {
            if (result == null || result.MetricLabels == null || result.MetricValues == null) return 0d;
            for (var i = 0; i < result.MetricLabels.Length && i < result.MetricValues.Length; i++) if (result.MetricLabels[i].IndexOf(label, StringComparison.OrdinalIgnoreCase) >= 0) return Parse(result.MetricValues[i]);
            return result.GrandTotal;
        }
        private static string MetricLines(ReportResult result)
        {
            if (result == null) return "لا تتوفر نتيجة.";
            var lines = new List<string>();
            for (var i = 0; i < result.MetricLabels.Length && i < result.MetricValues.Length; i++) lines.Add("• " + result.MetricLabels[i] + ": " + result.MetricValues[i]);
            return String.Join("\n", lines);
        }
        private static string FormatRows(IList<CloudRow> rows)
        {
            if (rows == null || rows.Count == 0) return "لا توجد سجلات في النطاق المحدد.";
            return String.Join("\n", rows.Select((x, i) => (i + 1).ToString(CultureInfo.InvariantCulture) + ". " + x.Name + " — " + x.Total + " " + (x.Quantity ?? String.Empty)));
        }
        private static bool Active(JObject o)
        {
            return o != null && !MoneyMath.B(o, "isDeleted") && !MoneyMath.B(o, "isArchived") &&
                !String.Equals(S(o, "status"), "deleted", StringComparison.OrdinalIgnoreCase);
        }
        private static bool InRange(string date, string from, string to) { var d = ServiceDailyInvoiceEngine.NormalizeDate(date); return String.CompareOrdinal(d, from) >= 0 && String.CompareOrdinal(d, to) <= 0; }
        private static string S(JObject o, string key, string fallback = "") { return o == null || o[key] == null || o[key].Type == JTokenType.Null ? fallback : o[key].ToString(); }
        private static double D(JObject o, string key) { return MoneyMath.D(o, key); }
        private static double Parse(string s) { double value; return MoneyMath.TryParseDoubleInput(s, out value) ? value : 0d; }
        private static string F(double value) { return (Double.IsNaN(value) || Double.IsInfinity(value) ? 0d : value).ToString("N2", CultureInfo.InvariantCulture); }
        private static string Currency(JObject store) { return " " + S(store, "currency", "ر.ي"); }
        private static bool HasAny(string text, params string[] words) { return words.Any(x => text.Contains(Normalize(x))); }
        private static string Normalize(string value)
        {
            return (value ?? String.Empty).Replace('أ', 'ا').Replace('إ', 'ا').Replace('آ', 'ا').Replace('ى', 'ي').Replace('ة', 'ه').ToLowerInvariant();
        }
    }
}
