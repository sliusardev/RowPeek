# 23. TLS з клієнтським сертифікатом

Розмір: M · Залежності: немає

## Навіщо

Керовані бази (AWS RDS, Google Cloud SQL, Azure, корпоративні PostgreSQL) часто вимагають власний CA або взаємний TLS (сертифікат клієнта). RowPeek підтримує власний CA окремо або разом із сертифікатом клієнта. Якщо CA не задано, перевірка використовує системне сховище довіри.

## Поведінка

1. У діалозі підключення, у групі TLS (там, де «Use TLS» і «Verify server certificate»), коли TLS увімкнено, — три поля з кнопками «Browse…»:
   - **CA certificate** (`.pem`, `.crt`) — сертифікат центру, яким перевіряється сервер замість системних;
   - **Client certificate** (`.pem`, `.crt`, або `.pfx`/`.p12`);
   - **Client key** (`.pem`, `.key`) — не потрібен для `.pfx`; поле ховається, якщо сертифікат `.pfx`/`.p12`.
   - **Key password** — поле пароля під ключем (для зашифрованого ключа або `.pfx`).
2. Поля необов'язкові. CA без клієнтського сертифіката — звичайний TLS з власним CA. Сертифікат без ключа (не `.pfx`) — помилка валідації «Choose the client key for this certificate.»
3. Шляхи з `~/` розгортаються (`ProfileDialog.ExpandHome`). Неіснуючий файл — червоне поле й профіль не зберігається.
4. Пароль ключа зберігається як інші паролі: лише в системному сховищі за опцією «Save passwords» (ключ `RowPeek/<id>/tlskey`), інакше запитується при підключенні (діалог пароля з поясненням «Password for the TLS client key {file}»).
5. «Test connection» перевіряє з цими файлами; помилки TLS показуються зрозуміло: «The server certificate is not signed by the chosen CA.», «The server did not accept the client certificate.» (замість сирого винятку — але сирий текст у підказці/журналі лишається).
6. Через SSH-тунель — як зараз: сертифікат сервера перевіряється без імені хоста (`VerifyCA`), з вибраним CA.
7. SQLite — групи TLS немає (як зараз).

## Технічний дизайн

- `Profile`: нові необов'язкові параметри в кінці record — `string? TlsCa = null, string? TlsCert = null, string? TlsKey = null`; `[JsonIgnore] public string TlsKeyPassword { get; set; } = "";`.
- `Profile.CreateConnection`:
  - **MySqlConnector** (`MySqlConnectionStringBuilder`): `SslCa = TlsCa`; для PEM — `SslCert`, `SslKey`; для `.pfx` — `CertificateFile`, `CertificatePassword`. Зашифрований PEM-ключ MySqlConnector не читає — **перевір**; якщо так, при зашифрованому PEM-ключі показуй помилку «Use an unencrypted key or a .pfx file for MySQL.» (або розшифровуй ключ у пам'ять через `RSA.ImportFromEncryptedPem` і передавай через `ProvideClientCertificatesCallback` — краще, якщо працює). Режим: з CA і перевіркою → `VerifyCA`/`VerifyFull` як зараз.
  - **Npgsql** (`NpgsqlConnectionStringBuilder`): `RootCertificate = TlsCa`, `SslCertificate = TlsCert`, `SslKey = TlsKey`, `SslPassword = TlsKeyPassword`. Для `.pfx` — `SslCertificate` приймає і pfx з паролем у `SslPassword` (перевір для Npgsql 9). Режим: CA + перевірка → `VerifyFull` (тунель — `VerifyCA`), як зараз.
  - `VerifyServer = false` + CA: CA ігнорується, попередження в діалозі «The CA is not used while server verification is off.»
- `DriverParameters`: ключі `SslCa`, `SslCert`, `SslKey`, `CertificateFile`, `CertificatePassword`, `Root Certificate`, `SSL Certificate`, `SSL Key`, `SSL Password` та їхні синоніми мають стати **зарезервованими** (не перевизначаються параметрами драйвера), як інші ключі, що їх задає RowPeek. Перевір, як працює `Reserved`/`ReservedKeys` (вони визначають синоніми через `DbConnectionStringBuilder`).
- `Secrets`: вид `tlskey` поруч із `db` і `ssh`: читання при підключенні й відкритті налаштувань, запис після успішного входу з уведеним паролем, видалення при вимкненні опції або видаленні профілю.
- `ProfileDialog`: поля з кнопками «Browse…» (`OpenFilePickerAsync`), видимість за TLS і розширенням сертифіката, валідація в `Read`.
- Імпорт/експорт підключень (пункт 22) і URL (пункт 21) переносять шляхи; пароль ключа — ніколи.

## Тести

- `ProfileTests`: JSON без нових полів читається; рядки підключення MySQL і PostgreSQL містять правильні ключі для PEM і PFX; зарезервовані ключі не перевизначаються параметрами драйвера; відсутній файл → профіль не зберігається.
- `SecretsTests`: `tlskey` пишеться й стирається як `db`/`ssh`.
- Live (нова змінна `ROWPEEK_TLS=1`, окремий клас `TlsTests`, за зразком `SshTests`): підключення до PostgreSQL і MySQL, що вимагають клієнтський сертифікат; успіх з правильним сертифікатом, зрозуміла помилка з чужим CA і без сертифіката.
- `ScreenshotTests`: діалог підключення з розгорнутою групою TLS.

### Live-тести в Docker

Із кореня репозиторію в Bash (на Windows — Git Bash) виконай `bash tests/RowPeek.Tests/tls.sh`. Потрібні Docker і OpenSSL. Скрипт створює дводенні сертифікати в `obj/tls`, включно зі стороннім CA, зашифрованим PKCS#8 та PFX. Запускає PostgreSQL 16 з автентифікацією `cert` на 127.0.0.1:5442 і MySQL 8.4 з `REQUIRE X509` на 127.0.0.1:3316. Перевір готовність через `docker logs rp23pg` і `docker logs rp23my` після завершення ініціалізації.

У PowerShell:

```powershell
$env:ROWPEEK_TLS = '1'
$env:ROWPEEK_TLS_DIR = "$PWD\obj\tls"
dotnet test tests/RowPeek.Tests --filter FullyQualifiedName~TlsTests
docker stop rp23pg rp23my
```

В Bash команду тестів можна запустити з префіксом `ROWPEEK_TLS=1 ROWPEEK_TLS_DIR="$PWD/obj/tls"`. Контейнери видаляються при зупинці. Після перевірки видали згенеровану теку `obj/tls`. Для інших портів зміни прив’язку в скрипті й задай `ROWPEEK_TLS_PG_PORT` і `ROWPEEK_TLS_MYSQL_PORT`. Для перевірки тунелю додай `ROWPEEK_SSH=1` та параметри SSH з `SshTests` (пароль). SSH-сервер має дозволяти переспрямування до 127.0.0.1 на обох тестових портах.

## Переклади

| English | Українська |
|---|---|
| CA certificate | Сертифікат CA |
| Client certificate | Сертифікат клієнта |
| Client key | Ключ клієнта |
| Key password | Пароль ключа |
| Browse… | Огляд… |
| Choose the client key for this certificate. | Виберіть ключ клієнта для цього сертифіката. |
| File not found: {0} | Файл не знайдено: {0} |
| Password for the TLS client key {0} | Пароль ключа TLS-клієнта {0} |
| The server certificate is not signed by the chosen CA. | Сертифікат сервера не підписано вибраним CA. |
| The server did not accept the client certificate. | Сервер не прийняв сертифікат клієнта. |
| The CA is not used while server verification is off. | CA не використовується, поки перевірку сервера вимкнено. |
| Use an unencrypted key or a .pfx file for MySQL. | Для MySQL використайте незашифрований ключ або файл .pfx. |

## Готово, коли

MySQL і PostgreSQL з власним CA і клієнтським сертифікатом (PEM і PFX) підключаються напряму й через SSH-тунель; пароль ключа ніде, крім системного сховища.

## Відхилення

- Рецепт винесено в [tls.sh](../../tests/RowPeek.Tests/tls.sh), щоб запускати однакову конфігурацію на обох рушіях. У [README](../../README.md#connect-with-a-private-ca-or-client-certificate) є інструкція для користувачів.
- MySqlConnector 3.0.0 не читає зашифрований PEM через `SslKey`. RowPeek завантажує його через `ProvideClientCertificatesCallback`. Для цього з’єднання пул вимкнено, бо параметри callback не входять до ключа пулу. Npgsql 9.0.4 приймає і зашифрований PEM, і PFX через `SslPassword`.
- MySQL повертає однаковий `AccessDenied` для помилки пароля та відсутнього сертифіката при `REQUIRE X509`. Повідомлення пропонує перевірити обидві причини й зберігає можливість повторити вхід.
