# ВышBuild — «Если зелёное — можно спать»

Микросервисная серверная часть приёма ДЗ «на сборку» (ДЗ3 КПО, синхронное межсервисное взаимодействие). C# / ASP.NET Core 8, Docker Compose.

## Запуск

```bash
docker compose up --build
```

* Gateway (единственная точка входа): <http://localhost:8080> → редирект на Swagger UI `/swagger`
* Swagger отдельных сервисов (для отладки, наружу не проброшены): `/swagger` внутри контейнеров `file-storing` и `file-analysis`
* Postman: `postman/VyshBuild.postman_collection.json` (переменная `baseUrl`, `submissionId`/`reportId` заполняются после первой сдачи автоматически)
* Примеры файлов для сдачи: `samples/` (`good.zip` — «собирается», `bad.zip` — нет точки входа, `unb.zip` — несбалансированные скобки, `empty.zip` — 0 КБ, `notes.txt` — не тот формат)

Быстрая демонстрация:
```bash
curl -F student=Ivan -F assignmentId=DZ-3 -F file=@samples/good.zip http://localhost:8080/submissions
curl http://localhost:8080/assignments/DZ-3/reports
open http://localhost:8080/assignments/DZ-3/dashboard
```

## Архитектура

```
Клиент ──HTTP──▶ API Gateway ──HTTP──▶ File Storing Service  (volume: файлы + сдачи)
                      │
                      └──────HTTP──▶ File Analysis Service  (volume: build reports)
```

### Как разрезаны ответственности

| Компонент | Отвечает за | Не делает | Данные |
|---|---|---|---|
| **File Storing** | приём и хранение файла (artifact), учёт сдачи (submission: кто/когда/задание/попытка/sha256), выдача файла | не анализирует содержимое | `/data/artifacts/*.bin`, `submissions.json` |
| **File Analysis** | эвристический анализ «на сборку», хранение и выдача build report, HTML-карточка | не хранит исходники, не знает про студентов | `/data/reports.json` |
| **API Gateway** | единый вход, валидация запроса, оркестрация «сохранить → проанализировать», агрегация сводки, перевод падений сервисов в понятные ответы | не хранит бизнес-данные | — |

У каждого сервиса **своё хранилище** (отдельные docker volume), общей БД нет. Анализ получает файл в теле запроса от Gateway и не ходит в Store — сервисы друг про друга не знают, связность только через Gateway.

## User flow

1. **Студент** сдаёт работу: `POST /submissions` (`student`, `assignmentId`, `file`).
2. Система фиксирует сдачу и сохраняет файл, сразу синхронно запускает анализ и сохраняет build report.
3. **Преподаватель** запрашивает аналитику: `GET /assignments/{assignmentId}/reports` (JSON со статусами и флагом `stats.allPassed`) или визуально `GET /assignments/{assignmentId}/dashboard`. Конкретный отчёт — `GET /reports/{id}`, «карточка билда» — `GET /reports/{id}/card`.

Несколько попыток по одному заданию поддержаны: каждая сдача — отдельная запись с номером попытки; `?latestOnly=true` оставляет только последнюю попытку каждого студента.

### API Gateway

| Метод | Путь | Назначение |
|---|---|---|
| POST | `/submissions` | сдать работу (multipart) |
| GET | `/submissions/{id}` | сдача + последний отчёт |
| GET | `/submissions/{id}/artifact` | скачать исходник |
| POST | `/submissions/{id}/reanalyze` | повторить анализ |
| GET | `/reports/{id}` · `/reports/{id}/card` | отчёт JSON / HTML-карточка |
| GET | `/assignments/{id}/reports[?latestOnly=true]` | сводка для преподавателя |
| GET | `/assignments/{id}/dashboard` | HTML-панель («светофор») |
| GET | `/health` | состояние gateway и сервисов |

## Сценарий сдачи end-to-end

1. Клиент → `POST gateway/submissions` (multipart). Gateway проверяет поля (иначе `400 VALIDATION`).
2. Gateway → `POST file-storing/submissions`: сервис кладёт файл в volume, пишет запись сдачи (id, время, номер попытки, sha256), возвращает `submission` с `artifact`.
3. Gateway → `POST file-analysis/analyze` (те же байты + `submissionId`, `assignmentId`): сервис прогоняет эвристики, сохраняет и возвращает `build report`.
4. Gateway → клиенту `201 { submission, report, status: "ANALYZED" }`.

## Что если Store или Analyze недоступен

| Ситуация | Поведение Gateway |
|---|---|
| **Store лежит при сдаче** | сдача не принята, ничего не анализируем → `503 {"error":"FILE_STORING_UNAVAILABLE","message":"Сервис 'file-storing' временно недоступен …","service":"file-storing"}` |
| **Analyze лежит при сдаче** | файл уже сохранён, поэтому ответ `202 Accepted` со `status: "SAVED_ANALYSIS_PENDING"`, `report: null` и блоком `error: ANALYSIS_UNAVAILABLE`. Клиент не пересдаёт повторно (нет дублей), а позже вызывает `POST /submissions/{id}/reanalyze` — Gateway достаёт файл из Store и повторяет анализ |
| **Analyze лежит при запросе сводки/отчёта** | `503 FILE_ANALYSIS_UNAVAILABLE` — без отчётов ответа нет |
| **Store лежит при запросе сводки** | деградация: сводка строится по отчётам, `partial: true`, в `warnings` причина (имена студентов не показаны) |
| Сервис ответил 4xx | пробрасывается клиенту как есть |
| Таймаут / отказ соединения / 5xx | считаются «недоступен» → 503 с понятным JSON, а не «вечный 500 без текста» |

Реализовано через типизированные исключения `UpstreamUnavailableException` / `UpstreamRejectedException` в клиентах и middleware в Gateway; в `/submissions` ветка Analyze обрабатывается отдельно (частичный успех).

## Алгоритм «проверки на сборку»

Код **не компилируется** — анализ эвристический (по условию допускается). Принимаются `.zip` с C#-проектом и одиночный `.cs`.
Проверки (`pass` / `warn` / `fail`), итог **SUCCESS**, если нет ни одного `fail`:

| Проверка | Суть | Уровень при провале |
|---|---|---|
| `non-empty` | файл не 0 КБ | fail |
| `size-limit` | ≤ 50 МБ | fail |
| `format` | zip открывается (не повреждён) / допустимое расширение | fail |
| `zip-safety` | нет `..`/абсолютных путей (zip-slip), ≤ 5000 файлов и ≤ 200 МБ распакованного (zip-bomb) | fail |
| `project-file` | есть хотя бы один `.csproj` (одного `.sln` недостаточно) | fail |
| `csproj-valid` | валидный XML, корень `<Project>`, есть Sdk и TargetFramework | fail (XML) / warn |
| `project-references` | каждый `ProjectReference` указывает на файл внутри архива | fail |
| `entry-point` | для `Exe`/Web/Worker-проектов есть `Program.cs` или `static Main`; для библиотек не требуется | fail |
| `sources` | есть `.cs` файлы | fail |
| `syntax-balance` | баланс `{} () []` во всех `.cs` с учётом комментариев, строк (обычных, verbatim, raw), символов | fail |
| `clean-archive` | в архиве нет `bin/obj/.git/.vs` (они игнорируются при анализе) | warn |
| `readme` | есть README | warn |

**Почему так:** это дёшево, детерминированно и безопасно (чужой код не исполняется), но ловит самые частые причины «не собралось» у студентов — забыли `Program.cs`, битый csproj, не положили соседний проект, обрезанный файл, пустой архив. Ограничение: не находит семантических ошибок (типы, пропущенные `using`); для этого нужна настоящая сборка `dotnet build` в песочнице (идея развития, не реализовано).

## Структура репозитория

```
docker-compose.yml
src/Gateway/        Program.cs (эндпоинты, сводка, дашборд), Clients.cs (HTTP-клиенты, ошибки)
src/FileStoring/    Program.cs (эндпоинты + файловый репозиторий)
src/FileAnalysis/   Program.cs (эндпоинты, репозиторий, HTML-карточка), BuildAnalyzer.cs (эвристики)
postman/            Postman-коллекция
samples/            тестовые сдачи
```

## Роль ИИ

Код подготовлен с помощью ИИ-ассистента, который помогал в разработке сайта, архивово с примерами работ, помогал правильно подобрать архитектуру и настроить doker