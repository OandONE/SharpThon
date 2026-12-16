# SharpThon برای Visual Studio Code

English: [README.md](README.md)

پشتیبانی زبان SharpThon در Visual Studio Code. این افزونه برای فایل‌های `.spy` فعال می‌شود و به Language Server مبتنی بر .NET در همین مخزن متصل می‌شود.

## قابلیت‌ها

### تجربه ویرایشگر

- رنگ‌بندی کد با TextMate برای کلمات کلیدی، اعلان‌ها، توابع داخلی، نوع‌های پایه، رشته‌ها (از جمله interpolation در f-string)، کامنت‌ها، عملگرها و اعداد. کامنت تک‌خطی به‌صورت پیش‌فرض با `#` است و `//` نیز پشتیبانی می‌شود.
- رنگ‌بندی معنایی برای تابع‌ها، پارامترها، متغیرها، کلاس‌ها، interfaceها، نوع‌های داخلی و توابع داخلی.
- تطبیق براکت‌ها، بستن خودکار جفت‌ها، قوانین تورفتگی و Folding ناحیه‌ها.
- Snippet برای تابع، کلاس، کنترل جریان، استثناها و خروجی.

### هوشمندی زبان

- تکمیل خودکار وابسته به متن برای کلمات کلیدی، اعلان‌ها، توابع داخلی و نام نوع‌ها.
- پیشنهاد فایل‌ها و پکیج‌های محلی `.spy` در `import`، کتابخانه‌های داخلی و اعضای آن‌ها در `require` و namespaceهای رایج .NET پس از `using`.
- پیشنهاد افزودن annotation نوع هنگام مشخص‌بودن نوع مقدار اولیه؛ برای نمونه تبدیل `result = get_number()` به `result: int = get_number()`.
- نمایش امضا و Docstringهای سه‌نقل‌قولی تابع‌ها، کلاس‌ها و ماژول‌های importشده هنگام Hover.
- نمایش امضای تابع و نام و نوع پارامترها هنگام نوشتن آرگومان‌ها.
- رفتن به محل تعریف، یافتن همه ارجاع‌ها و مشخص‌کردن محل استفاده در فایل فعال.
- Rename برای اعلان‌های یکتای تابع، کلاس و interface در فایل فعال.
- فهرست نمادها و Document Outline.
- جست‌وجوی نمادها در میان فایل‌های SharpThon که در حال حاضر باز هستند.
- نمایش زنده خطاهای Parser و Type Checker با رویکرد محافظه‌کارانه.
- Code Action برای افزودن annotation نوع استنباط‌شده. روی خط انتساب قرار بگیر و `Ctrl+.` را بزن؛ مثلاً ممکن است `result = Console.ReadLine()` را به `result: str = Console.ReadLine()` تبدیل کند.

### بررسی نوع‌ها

Type Checker فعلی موارد رایج و قابل‌تشخیص با اطمینان را گزارش می‌کند:

- ارسال آرگومان موقعیتی یا نام‌دار با نوع ناسازگار به تابع.
- آرگومان نامعتبر، تکراری، جاافتاده یا اضافی.
- سازگاری مقدارها با union typeهای ساده مانند `int | str` و `int | None`.
- مقداردهی اولیه یا انتساب مجدد ناسازگار به متغیرهای دارای نوع صریح یا استنباط‌شده.
- مقدار پیش‌فرض ناسازگار با annotation پارامتر.
- مقدار بازگشتی ناسازگار با نوع بازگشت تعریف‌شده.

برای نمونه، در کد زیر خطا گزارش می‌شود؛ چون `False` از نوع boolean است، نه integer:

```sharpthon
async def h(a: int) -> None:
    return None

await h(False)
```

این بررسی عمداً محافظه‌کارانه است. اگر نوع یک عبارت با اطمینان قابل‌تشخیص نباشد، آن را unknown در نظر می‌گیرد و خطای حدسی تولید نمی‌کند. این پیاده‌سازی هنوز Type Checker کاملی در سطح Pyright/Pylance نیست. تحلیل چندفایلی، تحلیل جریان کنترل، بررسی کامل اعضای کلاس، generic constraints و ایندکس‌گذاری سراسری importها همچنان در حال توسعه‌اند.

تکمیل .NET typeهای عمومی Runtime و اسمبلی‌های managed کنار Language Server را ایندکس می‌کند؛ هنوز همهٔ referenceهای دلخواه پروژه‌ها و packageهای جداگانهٔ کاربر را resolve نمی‌کند.

## پیش‌نیازها

- Visual Studio Code نسخه 1.85 یا جدیدتر.
- .NET 8 SDK یا Runtime برای اجرای Language Server.
- Node.js و npm فقط برای Build یا بسته‌بندی افزونه.

## نصب و توسعه

از همین پوشه اجرا کنید:

```sh
npm install
npm run compile
```

ریشه مخزن را در VS Code باز کنید. از بخش **Run and Debug → Run SharpThon Extension**، محیط Extension Development Host را اجرا کنید و سپس یک فایل `.spy` باز کنید.

به‌صورت پیش‌فرض، افزونه پروژه Language Server مجاور را اجرا می‌کند:

```sh
dotnet run --project ../sharpton_cs/SharpThon.LSP/SharpThon.LSP.csproj --no-launch-profile
```

برای استفاده از سرور Buildشده، مقدار `sharpthon.server.path` را روی مسیر مطلق فایل `SharpThon.LSP.dll` یا فایل اجرایی سرور قرار دهید. فایل DLL با دستور `dotnet` اجرا می‌شود. مسیرهای نسبی از اولین پوشه Workspace محاسبه می‌شوند.

## تست‌ها

برای اجرای تست‌های Language Server و کامپایلر از ریشه مخزن:

```sh
dotnet test sharpton_cs/SharpThon.Tests/SharpThon.Tests.csproj
```

برای کامپایل افزونه از همین پوشه:

```sh
npm run compile
```

## فرمان‌ها

- **SharpThon: Restart Language Server** — راه‌اندازی مجدد Language Server.
- **SharpThon: Show Language Server Output** — نمایش خروجی Language Server.

## نسخه‌بندی

نسخه افزونه VS Code مستقل از نسخه زبان و Runtime مربوط به SharpThon است؛ بنابراین شماره نسخه و چرخه انتشار این دو لازم نیست یکسان باشد.

## نقشه راه

- ایندکس پایدار Workspace و نمادهای چندفایلی، شامل فایل‌های بسته‌شده.
- تحلیل سراسری import و پیشنهاد خودکار import به همراه Code Actionها؛ تکمیل فعلی فقط فایل‌ها و پکیج‌های `.spy` کنار فایل را بررسی می‌کند.
- استنباط نوع کامل‌تر، scopeها، اعضای کلاس و generic typing.
- Rename مبتنی بر scope برای متغیرهای محلی و پارامترها و Refactoringهای بیشتر.
- Code Action و Quick Fix.
- Inlay Hints و قالب‌بندی کد.
- تنظیمات Workspace و بهبود کارایی تحلیل.

پشتیبانی Debugger عمداً خارج از محدوده فعلی این افزونه است.
