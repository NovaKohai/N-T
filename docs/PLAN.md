# خطة التحسينات الشاملة الدقيقة: N&T (NeoDM) v1.5.0

وثيقة معمارية وتفصيلية متقدمة لتنفيذ 5 ميزات جوهرية مع تغطية كافة الحالات الخاصة (Edge Cases) وآليات الأمان لترقية البرنامج إلى 10/10.

---

## جدول حالة المراحل والتنفيذ

| المرحلة | الميزة | الحالة | الملاحظات ونقاط التحقق |
|---|---|---|---|
| **المرحلة 1** | **Torrent Force Reannounce & Tracker Cooldown** | ✅ **مكتملة ومختبرة بنسبة 100%** | اجتازت اختبارات الوحدة الـ 23 وبوابة `build.ps1` بالكامل. |
| **المرحلة 2** | **YouTube Quality & Audio-Only Selector with FFmpeg Guard** | ✅ **مكتملة ومختبرة بنسبة 100%** | اجتازت اختبارات الـ Fallback ووسائط yt-dlp وشريط تنبيه FFmpeg بالكامل. |
| **المرحلة 3** | **Adaptive HTTP 429 & 503 Backoff** | ✅ **مكتملة ومختبرة بنسبة 100%** | اجتازت فحص Retry-After وصيغ التاريخ وسقف الـ 5 دقائق والـ Jitter وتنسيق الـ Host. |
| **المرحلة 4** | **Batch / Page Link Grabber** | ✅ **مكتملة ومختبرة بنسبة 100%** | تشمل تجزئة الدفعات (Chunking) وتمرير `Referer` و `Cookies` وبوابة Native Messaging. |
| **تحسين الواجهة** | **Modern What's New & Updates Layout** | ✅ **مكتملة ومختبرة بنسبة 100%** | كروت Fluent حديثة، Hero Banner، Smart Filter Bar، Zero-Brush Data Model. |
| **المرحلة 5** | Subtitle Auto-Pairing | ⏳ **المرحلة القادمة** | ربط الملفات بنفس الـ Base Filename وحفظ الترجمة بترميز UTF-8 with BOM. |

---

## تفاصيل التنفيذ الفعلي لما تم إنجازه

### المرحلة 1: تحديث مصادر وتراكرز التورنت (Torrent Force Reannounce & Cooldown)
1. **محرك التورنت (`src/NT.Torrent/`):**
   - **نموذج البيانات ([src/NT.Torrent/TorrentModels.cs](file:///f:/Projects/NeoDM/src/NT.Torrent/TorrentModels.cs)):**
     - تحديث السجل `TorrentTrackerInfo` ليتضمن الحقول الزمنية: `TimeSpan MinUpdateInterval` و `TimeSpan TimeSinceLastAnnounce`.
     - إنشاء السجل `TorrentReannounceResult(bool Success, int EligibleTrackers, TimeSpan? CooldownRemaining, DateTimeOffset? LastAnnounced, string? Message)`.
   - **منطق الإعلان والتهدئة ([src/NT.Torrent/TorrentService.cs](file:///f:/Projects/NeoDM/src/NT.Torrent/TorrentService.cs)):**
     - تحديد فترة التهدئة الافتراضية: `DefaultReannounceCooldown = TimeSpan.FromSeconds(30)`.
     - حفظ توقيت آخر إعلان `LastReannounced` لكل مهمة تورنت داخل فئة `Entry`.
     - تطبيق دالة `ReannounceAsync(string id, bool force = false)` مع التحقق من انتهاء الـ Cooldown واحترام `MinUpdateInterval` لكل تراكر، واستدعاء `tm.AnnounceAsync()` و `tm.ScrapeAsync()`.
     - إضافة دالة `GetLastReannounced(string id)`.

2. **الواجهة الرسومية والوسيط (`src/NT.App/`):**
   - **الوسيط ([src/NT.App/TorrentController.cs](file:///f:/Projects/NeoDM/src/NT.App/TorrentController.cs)):**
     - إضافة الدوال الوسيطة `ReannounceAsync` و `GetLastReannounced`.
   - **واجهة تفاصيل التورنت ([src/NT.App/TorrentDetailsWindow.xaml](file:///f:/Projects/NeoDM/src/NT.App/TorrentDetailsWindow.xaml) و [xaml.cs](file:///f:/Projects/NeoDM/src/NT.App/TorrentDetailsWindow.xaml.cs)):**
     - إضافة زر التحديث `ReannounceButton` وعنصر نص الحالة `TrackerStatusText` وعمودي جدول التراكرات: `Min interval` و `Last announced`.
     - تفعيل مؤقت تنازلي `_cooldownTimer` (1 ثانية) يحدث الزر تفاعلياً: `Update trackers ({sec}s)` مع استعادة التهدئة النشطة عند فتح النافذة.

3. **اختبارات الوحدة والتحقق ([tests/NT.Torrent.Tests/Program.cs](file:///f:/Projects/NeoDM/tests/NT.Torrent.Tests/Program.cs)):**
   - إضافة اختبار وحدة شامل `force reannounce: executes tracker announce, respects cooldown and min_interval`.
   - التحقق من نجاح الإعلان الأول، حظر الإعلان الثاني بالـ Cooldown، تجاوز الحظر بـ `force: true`، وتطابق فترات التراكر. (23/23 نجاح).

---

### المرحلة 2: اختيار جودة وصيغة اليوتيوب مع فحص FFmpeg (YouTube Quality & FFmpeg Guard)
1. **المحرك المشترك والمساعدات (`src/NT.Core/`):**
   - **صنف المساعدات المتقدمة ([src/NT.Core/YtDlpFormatHelper.cs](file:///f:/Projects/NeoDM/src/NT.Core/YtDlpFormatHelper.cs)):**
     - إدارة وتطبيع مستويات الدقة: `Best`, `1080`, `720`, `480`, `M4a`, `Mp3`.
     - استخراج خيارات الجودة من المعامل الصريح أو من الوسوم وعلامات الروابط (`#mp3`, `#audio`, `quality=1080`, إلخ).
     - توفير سلاسل صيغ مرنة مع Fallback ذكي تمنع فشل التحميل إذا كانت الجودة المطلوبة غير متوفرة للفيديو.
     - بناء مصفوفة المعاملات لـ `yt-dlp` مع دعم مجلد `--ffmpeg-location`، وحذف معرّف التجزئة `#...` من رابط الفيديو الأصلي.
   - **نماذج البيانات وإدارة التحميل ([src/NT.Core/Models.cs](file:///f:/Projects/NeoDM/src/NT.Core/Models.cs) و [DownloadManager.cs](file:///f:/Projects/NeoDM/src/NT.Core/DownloadManager.cs)):**
     - توسيع `DownloadRequest` ليشمل خاصية `Quality` مع الحفاظ على التوافق الكامل.
     - تحويل دوال `FindFfmpeg()`, `FindYtDlp()`, و `IsYoutubeUrl()` إلى دوال عامة `public static`.
     - في `DownloadYoutubeAsync`: تطبيق وسائط `YtDlpFormatHelper`، والتحقق الصارم من وجود FFmpeg لتحويل MP3 أو الدمج، وتحديث امتداد واسم الملف الهدف تلقائياً (`.mp3` أو `.m4a` أو `.mp4`)، ومعالجة نقل الملف الناتج ذرياً مهما كانت تسمية `yt-dlp`.

2. **نافذة إضافة التنزيل (`src/NT.App/`):**
   - **الواجهة الرسومية ([src/NT.App/AddDownloadWindow.xaml](file:///f:/Projects/NeoDM/src/NT.App/AddDownloadWindow.xaml)):**
     - إضافة حاوية `MediaOptionsPanel` المدمجة مع القائمة المنسدلة `QualityCombo`.
     - إضافة شريط التنبيه التحذيري `FfmpegWarningCard` بالنمط البصري الأصلي المتناسق مع البطاقات التحذيرية للبرنامج.
   - **المنطق البرمجي ([src/NT.App/AddDownloadWindow.xaml.cs](file:///f:/Projects/NeoDM/src/NT.App/AddDownloadWindow.xaml.cs)):**
     - إظهار قائمة الجودة حصرياً عند إدخال رابط يوتيوب (`IsYoutubeUrl`).
     - إظهار شريط تنبيه `FfmpegWarningCard` فقط إذا اختار المستخدم جودة تتطلب الدمج أو التحويل الصوتي (`Best`, `1080p`, `mp3`) وكان `FFmpeg` غير متوفر على الجهاز، مع إخفائه فوراً عند اختيار `720p` أو `m4a`.
     - تحديث امتداد اسم الملف التلقائي في `NameInput` (`audio.mp3` أو `audio.m4a` أو `video.mp4`) إذا لم يقم المستخدم بتعديل الاسم يدوياً.
     - تمرير قيمة الجودة المختارة في كائن `DownloadRequest`.

3. **اختبارات الوحدة وبوابة البناء:**
   - **اختبارات الجودة ([tests/NT.Tests/YoutubeQualityTests.cs](file:///f:/Projects/NeoDM/tests/NT.Tests/YoutubeQualityTests.cs)):**
     - فحص دقيق لتطبيع أسماء الجودات، وسلاسل الـ Fallback، ووسائط `yt-dlp` لـ MP3، و M4A، و 1080p و 720p و Best.
     - اجتياز اختبارات `NT.Tests` (55/55) واختبارات `NT.App.AdvancedTests` (49/49).

---

### المرحلة 3: التعامل التكيفي مع أخطاء السيرفرات (Adaptive HTTP 429 & 503 Backoff)
1. **صنف المنسق المركزي للمضيفين ([src/NT.Core/HostRateLimiter.cs](file:///f:/Projects/NeoDM/src/NT.Core/HostRateLimiter.cs)):**
   - **قراءة ترويسة `Retry-After` بكلا الصيغتين:**
     - صيغة الثواني العددية (`Retry-After: 120`).
     - صيغة التاريخ العالمي HTTP-Date (`Retry-After: Wed, 21 Oct 2026 07:28:00 GMT`) واحتساب الفارق الزمني `Delta = Date - UtcNow`.
     - في حال غياب الترويسة، أو كونها نصاً غير صالح، أو تاريخاً قديماً منقضياً، يرجع تلقائياً للتدرج الأسي `ComputeExponentialBackoff(attempt)` (2s, 4s, 8s, 16s... حتى 60s).
   - **سقف التأخير الأقصى (Max Cap) بحجم 5 دقائق (300 ثانية):**
     - إذا طلب السيرفر وقتاً يتجاوز 5 دقائق، يتم إرجاع قرار تجاوز السقف `ExceededCap == true`، ورمي `RateLimitExceededException`.
   - **تطبيق العشوائية التوزيعية (Random Jitter ±15%):**
     - تعديل زمن الانتظار بضرب القيمة في معامل عشوائي بين `0.85` و `1.15` لمنع تزامن اتصالات الأجزاء عند انقضاء المهلة (Thundering Herd).
   - **تنسيق المضيف والتحكم في الاتصالات:**
     - عند حدوث الخطأ، يتم خفض السعة المسموح بها للمضيف `MaxConcurrency` إلى 1 لجميع الأجزاء والطلبات المتجهة لنفس النطاق.
     - استدعاء `WaitIfNeededAsync(host, token)` لتأخير أي طلبات جديدة مع احترام رمز الإلغاء.
     - استعادة السعة الأصلية فور نجاح أول طلب عبر `RecordSuccess`.

2. **الربط مع محرك التنزيل وجدولة الأجزاء ([src/NT.Core/DownloadManager.cs](file:///f:/Projects/NeoDM/src/NT.Core/DownloadManager.cs) و [SegmentScheduler.cs](file:///f:/Projects/NeoDM/src/NT.Core/SegmentScheduler.cs)):**
   - في `SendAsync`: رصد استجابات 429 و 503، وتسجيلها في `_hostLimiter`. إذا تجاوزت السقف الأقصى، يتم رمي `RateLimitExceededException`.
   - في `RunAsync`: التقاط `RateLimitExceededException` وتحويل حالة التحميل فوراً إلى `Paused` مع رسالة خطأ واضحة بالمدة المطلوبة بدلاً من تجميد مسار العمليات.
   - في استثناءات إعادة المحاولة `IsRetryable`: انتظار المدة المتبقية المحسوبة للمضيف مع تمرير `token` لـ `Task.Delay` للاستجابة اللحظية عند الإيقاف المؤقت أو الإلغاء.
   - في `SegmentScheduler.cs`: قراءة `allowedSegments = _hostLimiter.GetAllowedConcurrency(host, options.MaxSegments)` لتحديد عدد الأجزاء المتزامنة وقصرها على 1 أثناء التهدئة، وتعليق التجزئة الديناميكية (Dynamic Splitting) لحين تعافي السيرفر.

3. **اختبارات الوحدة وبوابة البناء:**
   - **ملف الاختبارات ([tests/NT.Tests/RateLimitBackoffTests.cs](file:///f:/Projects/NeoDM/tests/NT.Tests/RateLimitBackoffTests.cs)):**
     - اختبار قراءة الثواني وصيغ HTTP-Date.
     - اختبار السقوط التلقائي إلى التدرج الأسي عند غياب الترويسة أو خطئها.
     - اختبار دقة حدود الـ Jitter بنسبة ±15%.
     - اختبار تجاوز سقف الـ 5 دقائق.
     - اختبار تنسيق اتصالات المضيف الواحد وعزلها عن المضيفين الآخرين واستعادة السعة عند النجاح.
     - اختبار تكاملي مع `DownloadManager` يؤكد تحول المهمة إلى `Paused` مع رسالة الخطأ المناسبة عند تلقي طلب تأخير يتجاوز السقف.
     - اختبار سرعة الاستجابة للإلغاء (<500ms) عبر `CancellationToken`.
   - **نتائج التشغيل:**
     - نجاح جميع اختبارات `NT.Tests` (56/56).
     - نجاح بوابة البناء الشاملة `build.ps1` بالكامل مع 0 أخطاء و 0 كلمات محظورة عبر 246 ملفاً.

---

### المرحلة 4: أداة سحب روابط ووسائط الصفحة (Batch / Page Link Grabber) - [حالة التنفيذ: ✅ مكتمل بنجاح]
1. **قائمتي سياق المتصفح (Context Menus)**:
   - إضافة خياري `"Download all links with N&T"` و `"Download all media on this page with N&T"` بسياق الصفحة (`contexts: ['page']`) في `extension/background.js`.
2. **استخراج الروابط وتنظيفها في المتصفح (`extension/content.js`)**:
   - تطبيق `cleanGrabUrl`: تحويل المسارات النسبية إلى عناوين مطلقة عبر `new URL(trimmed, base)`.
   - استبعاد الروابط الفارغة، روابط الأنكود (`#...`)، والسكربتات (`javascript:`), والبريد (`mailto:`), والبيانات والوسائط المؤقتة (`data:`, `blob:`), والبروتوكولات غير المدعومة (حصر التحميل على `http:` و `https:`).
   - تجريد الـ Hash (`u.hash = ''`) لأن الـ Anchors لا تُرسل للخوادم.
   - تطبيق Deduplication فوري باستخدام `Set` لمنع تكرار الروابط.
   - استخراج وسائط الصفحة في `extractPageMedia`: يشمل وسوم `<video>`, `<audio>`, `<img>` مع تحليل سمات `srcset`, وعناصر الوسائط المكتشفة سابقاً في الشريط، والروابط التي تنتهي بامتدادات وسائط مدعومة.
3. **تجزئة الدفعات (Chunking) وتمرير الكوكيز والـ Referer (`extension/background.js`)**:
   - سحب ملفات تعريف الارتباط عبر `chrome.cookies.getAll` (بما فيها `HttpOnly`) وتنسيقها في ترويسة `Cookie`.
   - استخدام `pageUrl` كـ `Referer` افتراضي مرافق لجميع الروابط.
   - تقسيم القوائم الكبيرة إلى دفعات بحجم 150 عنصراً وتمرير `batchId`, `chunkIndex`, `totalChunks`, `isLastChunk`.
4. **دعم الـ Chunks في الجسر ومضيف الرسائل (`src/NT.NativeHost/Program.cs`)**:
   - دعم إجراء `action: "batch-chunk"` والتحقق من سلامة البيانات وعدد الدفعات وإعادة توجيهها للبرنامج المكتبي عبر الـ Named Pipe.
   - دعم استخراج وتمرير `cookie` و `referer` في كل من `import-batch` و `batch-chunk`.
5. **إعادة تجميع الدفعات وتمرير البيانات للنافذة (`src/NT.Core/BatchChunkCollector.cs` & `src/NT.App`)**:
   - بناء مجمع الدفعات `BatchChunkCollector` الآمن خيطياً (Thread-Safe) القادر على تجميع الدفعات بالترتيب الصحيح حتى لو وصلت خارج الترتيب (Out-of-Order).
   - تطبيق مهلة زمنية تلقائية (30 ثانية) لتنظيف الدفعات المهجورة أو غير المكتملة `PruneStaleBatches`.
   - تحديث `NativeBridge` و `App.xaml.cs` و `MainWindow.Actions.cs` و `BulkImportWindow.xaml.cs` لاستقبال `defaultReferer` و `defaultCookies` وتضمينهما في كائنات `DownloadRequest` لتفادي أخطاء `403 Forbidden`.
6. **الاختبارات والتحقق المكتملة:**
   - **اختبارات المتصفح (`tests/extension-batch-tests.cjs`):** 4/4 اختبارات ناجحة شملت تنظيف الروابط، إزالة الأنكود، النسبية للمطلقة، تجميع الوسائط مع `srcset`، تجزئة الدفعات إلى 150 عنصراً، وتمرير الـ Cookies والـ Referer.
   - **اختبارات محرك التجميع (`tests/NT.Tests/BatchChunkCollectorTests.cs`):** اختبار التجميع الفردي، التجميع المتعدد بالترتيب وخارج الترتيب، استبدال الدفعات المكررة بأمان، وتنظيف الدفعات المنتهية الصلاحية بعد المهلة.
   - **نتائج التشغيل:**
     - نجاح جميع اختبارات `NT.Tests` (57/57).
     - نجاح جميع اختبارات الإضافة (106/106).
     - نجاح اختبارات الـ WPF المتقدمة (49/49).
     - نجاح بوابة البناء الشاملة `build.ps1` بالكامل مع 0 أخطاء و 0 كلمات محظورة عبر 249 ملفاً.

---

## 2. تفاصيل الميزات المتبقية والـ Edge Cases الهندسية

### المرحلة 4 [ميزة 1]: أداة سحب روابط ووسائط الصفحة (Batch / Page Link Grabber)
* **المسار**: `extension/content.js` ⟷ `extension/background.js` ⟷ `src/NT.NativeHost` ⟷ `src/NT.App (BulkImportWindow)`
* **الفلترة والتنظيف في المتصفح (`content.js`)**:
  - استخراج الروابط من وسوم `<a href>` أو الوسائط (`<video>`, `<audio>`, `<img>`, `<source>`).
  - تحويل المسارات النسبية إلى عناوين مطلقة كاملة باستخدام `new URL(href, document.baseURI).href`.
  - إزالة روابط الـ Anchors (`#...`)، والسكربتات (`javascript:...`)، وعناوين البريد (`mailto:...`)، والـ `data:`، والـ `blob:`.
  - تطبيق Deduplication فوري عبر `Set` لمنع إرسال نفس الرابط مراراً.
* **إرسال الدفعات (Chunking) لتفادي حدود الـ Native Messaging**:
  - تجزئة القائمة وإرسالها على دفعات متتالية مع معرّف دفعة `batchId` و `chunkIndex` و `isLastChunk`.
  - يقوم البرنامج المكتبي بتجميع الدفعات قبل فتح أو تحديث `BulkImportWindow`.
* **تمرير `Referer` و `Cookies` لتفادي أخطاء 403 Forbidden**:
  - يتم سحب الـ Cookies عبر `chrome.cookies` في `background.js` لضمان الحصول على ملفات تعريف الارتباط المحمية بـ `HttpOnly`.
  - إرسال `pageUrl` كـ `Referer` افتراضي مرافق لجميع الروابط.

---

### المرحلة 5 [ميزة 5]: الربط والتنزيل التلقائي لملفات الترجمة (Subtitle Auto-Pairing)
* **المسار**: `extension/sniff.js` ⟷ `extension/content.js` ⟷ `src/NT.Core/DownloadManager.cs`
* **تمرير الترجمة كـ Metadata مرتبطة بالطلب الأساسي**:
  - تضمين رابط ملف الترجمة المكتشف (.vtt / .srt) داخل خاصية `SubtitleUrl` في نفس كائن `DownloadRequest`.
* **الربط الاسمي الذري (Atomic Base-Filename Matching)**:
  - مطابقة الاسم النهائي لملف الترجمة مع ملف الفيديو حتى لو تم تغيير الاسم لمنع التعارض وإضافة رقم تسلسلي مثل `Movie (1).mp4` و `Movie (1).srt`.
* **الترميز المتوافق عالمياً (UTF-8 with BOM)**:
  - حفظ ملف الترجمة بـ `new UTF8Encoding(true)` بعد قراءته لمنع تكرار الـ BOM إذا كان موجوداً مسبقاً، ولضمان قراءة نصوص اللغة العربية دون تشويه في كافة مشغلات الوسائط.

---

## 3. خطة التحقق والاختبارات المتبقية

1. **اختبارات وحدة التورنت**: ✅ مكتملة بنجاح (اجتياز 23/23 اختباراً).
2. **اختبارات خيارات جودة اليوتيوب**: ✅ مكتملة بنجاح (اجتياز 55/55 اختباراً في NT.Tests).
3. **اختبارات الـ Backoff**: ✅ مكتملة بنجاح (اجتياز 56/56 اختباراً في NT.Tests).
4. **اختبارات سحب الروابط والـ Chunking**: ✅ مكتملة بنجاح (اجتياز 57/57 اختباراً في NT.Tests و 106/106 في اختبارات الإضافة).
5. **اختبارات الترجمة**: اختبار تطابق أسماء الملفات وحفظ الترجمة بترميز UTF-8 with BOM.
6. **بوابة البناء الكاملة**: استمرار اجتياز `build.ps1` بدون أي مخالفات لقواعد الكلمات المحظورة.
