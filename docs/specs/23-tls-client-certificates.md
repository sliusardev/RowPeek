# 23. TLS з клієнтським сертифікатом

Розмір: M · Залежності: немає

## Навіщо

Керовані бази (AWS RDS, Google Cloud SQL, Azure, корпоративні PostgreSQL) часто вимагають власний CA або взаємний TLS (сертифікат клієнта). Зараз RowPeek уміє лише «TLS увімкнено» (`Profile.Remote`) і «перевіряти сертифікат сервера» (`VerifyServer`) з системним сховищем довіри.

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

### Рецепт для live-тестів (Docker)

Задокументуй у шапці `TlsTests` (і перевір, що працює):

```bash
# CA, сертифікати сервера (CN=localhost) і клієнта (CN=rowpeek)
openssl req -x509 -newkey rsa:2048 -nodes -days 365 -subj "/CN=rowpeek-test-ca" -keyout ca.key -out ca.crt
openssl req -newkey rsa:2048 -nodes -subj "/CN=localhost" -keyout server.key -out server.csr
openssl x509 -req -in server.csr -CA ca.crt -CAkey ca.key -CAcreateserial -days 365 -out server.crt \
  -extfile <(printf "subjectAltName=DNS:localhost,IP:127.0.0.1")
openssl req -newkey rsa:2048 -nodes -subj "/CN=rowpeek" -keyout client.key -out client.crt.csr
openssl x509 -req -in client.crt.csr -CA ca.crt -CAkey ca.key -CAcreateserial -days 365 -out client.crt
openssl pkcs12 -export -inkey client.key -in client.crt -out client.pfx -passout pass:keypass

# PostgreSQL 16 на 127.0.0.1:5442: ssl=on, у pg_hba "hostssl all rowpeek 0.0.0.0/0 cert"
# MySQL 8 на 127.0.0.1:3316: --ssl-ca/--ssl-cert/--ssl-key, користувач rowpeek ... REQUIRE X509
```

Змінні: `ROWPEEK_TLS_DIR` (тека з файлами), `ROWPEEK_TLS_PG_PORT`, `ROWPEEK_TLS_MYSQL_PORT`. Контейнери після тестів видалити. На Windows у Git Bash — `MSYS_NO_PATHCONV=1` перед `docker run` з шляхами `-v`.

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
