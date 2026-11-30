# PTcheck — Kiểm tra lại QA Audit (phần Backend)

- **Ngày kiểm tra:** 2026-11-27 (12:59, UTC+7)
- **Nhánh / commit:** `fix/md` @ `f894e9b` (baseline trong báo cáo QA: `21adec4`)
- **Kịch bản:** `.agents/skills/verify-toeicmaster-be` (môi trường tạm: API `127.0.0.1:15100`, PostgreSQL Docker `postgres:16-alpine`; Redis/MinIO/SMTP được stub). Không chạm Neon hay DB dùng chung.
- **Nguồn issue:** QA Audit Action Report — Le Thang (2026-11-23)

## Kết luận

**Backend ổn định.** Build sạch, 683/683 test pass, và toàn bộ issue backend trong báo cáo (11 issue) đều đã được xác nhận là đã sửa, bằng gọi HTTP thật lên môi trường tạm, kiểm tra DB và đọc code.

**Frontend build/test ổn định nhưng còn issue mở** (xem mục 4): `npm run check` pass, unit test 871/871, E2E 66/69 (2 fail do lỗi test). Còn mở: **CRIT-03** (5 `<dialog open>`), **MED-16** (`window.confirm`, paste bị chặn âm thầm), **contract FE lệch BE** (11 upload và 4 response 429), MED-09 mới làm một phần.

## 1. Bộ kiểm tra chuẩn (AGENTS.md §3)

| Lệnh | Kết quả |
| :--- | :--- |
| `dotnet restore TOEICMaster.slnx --locked-mode` | PASS |
| `dotnet format TOEICMaster.slnx --verify-no-changes --no-restore` | PASS |
| `dotnet build TOEICMaster.slnx -c Release --no-restore` | PASS (0 warning, 0 error) |
| `dotnet test TOEICMaster.slnx -c Release --no-build` | **PASS 683/683** (có `TOEICMASTER_TEST_POSTGRES` trỏ tới Postgres tạm đã migrate, giống CI) |

Nếu chạy test mà không đặt `TOEICMASTER_TEST_POSTGRES` thì 231/683 test API fail với lỗi `Environment variable TOEICMASTER_TEST_POSTGRES is required`. Đây là do môi trường, không phải lỗi code.

Snapshot OpenAPI so với `docs/contracts/openapi.json` chỉ khác ở `servers.url` (`localhost` so với `127.0.0.1:15100`), đúng như dự kiến.

## 2. Kết quả kiểm tra từng issue Backend

| Issue | Mức | Kết quả | Bằng chứng |
| :--- | :--- | :--- | :--- |
| **NEW-HIGH-02** Chiếm tài khoản khi đăng ký đang chờ xác thực | HIGH | ✅ ĐÃ SỬA | Attacker đăng ký email nạn nhân → `202`, `users.PasswordHash = NULL` (mật khẩu chỉ nằm ở `email_verification_challenges.PendingPasswordHash`). Nạn nhân đăng ký lại → `202`, verify OTP mới nhất → `204`. Login bằng **mật khẩu attacker → 401**, mật khẩu nạn nhân → `200`. |
| **NEW-HIGH-01** JWT Admin cũ còn hiệu lực sau khi bị giáng cấp | HIGH | ✅ ĐÃ SỬA | Promote `ADMIN` → token mới gọi `GET /admin/users` = `200`. Admin khác demote về `USER` → **token cũ = 401**; dùng token cũ để tự nâng lại `ADMIN` → **401**, DB `Role` giữ nguyên `0`. |
| **NEW-HIGH-01** JWT Admin cũ còn hiệu lực sau khi bị khóa | HIGH | ✅ ĐÃ SỬA | Admin bị lock (`204`, `IsActive=f`) → **token cũ = 401**; tự mở khóa bằng token cũ → **401**, `IsActive` vẫn `f`; login lại → `401`. Cơ chế: `OnTokenValidated` + `EfAccessTokenPrincipalValidator` so khớp `IsActive`, `Role`, `SecurityStamp`. |
| **HIGH-13** DIRECT Speaking Part 4 trả `"callerIntro": null` | HIGH | ✅ ĐÃ SỬA | `SpeakingTestQuestionContentDto.CallerIntro` và `SpeakingContentDto.CallerIntro` có `JsonIgnore(WhenWritingNull)`; test `SpeakingDirectSerializationTests` xác nhận key bị bỏ khi null. |
| **HIGH-14** Thiếu media MinIO trả 500 | HIGH | ✅ ĐÃ SỬA (xác nhận lại) | `GET /admin/writing/media/{id}` → `404`, `GET /writing/media/{id}` → `404` (MinIO đang stub, không có 500). |
| **MED-07** Replay refresh token không thu hồi token family | MED | ✅ ĐÃ SỬA | Rotate R1→R2 `200`; replay R1 → `401`; dùng R2 (token kế tiếp) → **`401`**; số phiên còn active = `0`. |
| **MED-08** Đăng ký lưu user PENDING trước khi gửi SMTP, không có outbox | MED | ✅ ĐÃ SỬA | SMTP không kết nối được nhưng register vẫn `202`; mail nằm trong `email_outbox_messages` (`Status=0`, `AttemptCount=1`, `LastError=Connection refused`) và worker tự retry. |
| **MED-14** Endpoint có rate-limit thiếu khai báo 429 trong OpenAPI | MED | ✅ ĐÃ SỬA | Toàn bộ endpoint có `[EnableRateLimiting]` (Auth ×10, Profile password, Pronunciation, Speaking recording/consent) đều khai báo `429`. Runtime: lần register thứ 6/phút → `429` ProblemDetails. |
| **NEW-MED-06** Upload trong OpenAPI không phải `multipart/form-data` binary | MED | ✅ ĐÃ SỬA | Cả 14 operation upload đều dùng `multipart/form-data` với `format: binary`. |
| **MED-10** `AllowedHosts: "*"` | LOW | ✅ ĐÃ SỬA | `appsettings.json`: `"localhost;127.0.0.1;[::1]"`. |
| **LOW-03** AutoMapper còn đăng ký / còn package | LOW | ✅ ĐÃ SỬA | Không còn tham chiếu AutoMapper trong `src`, `.csproj`, `.props` hay `packages.lock.json`. |
| **LOW-01** Seeder chưa nhận `ApplicationStopping` | LOW | ⚠️ GẦN XONG | `ExamDataSeeder` và `FlashcardDataSeeder` đã nhận `app.Lifetime.ApplicationStopping` (`Program.cs:67-68`). Riêng `--seed-admin` vẫn dùng `CancellationToken.None` (`Program.cs:109`), tác động thấp vì đây là CLI chạy một lần. |
| **NEW-LOW-02** Importer Speaking Excel gọi endpoint không tồn tại | LOW | ℹ️ BE xác nhận | `POST /admin/speaking/tests/import` → `405`: BE không có endpoint này. Việc còn lại là phía FE (gỡ `import-test-modal.tsx`) hoặc quyết định có làm endpoint hay không. |

Kiểm tra thêm:
- Lỗi trả về không lộ stack trace: JSON hỏng → `400 ValidationProblemDetails`.
- `server.log` không có dòng `fail`/`crit`. Có 45 `SocketException` đều ở mức `warn` từ `EmailOutboxProcessor` (SMTP stub, đúng như dự kiến) và 1 cảnh báo license MediatR.

## 3. Ghi chú về công cụ verify

- `scripts/control-be.sh launch` **không chạy được trên macOS** vì dùng `setsid` (lỗi `setsid: command not found` ở dòng 90). Container, migration và seed admin vẫn chạy xong; mình khởi động API thủ công bằng `nohup` với đúng bộ biến môi trường của script. **Đề xuất:** fallback sang `nohup` khi không có `setsid` (chưa sửa script vì là file dùng chung).
- Rate-limit `EmailDelivery` là 5 request/phút/IP cho register, resend và forgot. Khi viết kịch bản cần gom số lần register hoặc chờ hết window.
- `PATCH /admin/users/{id}` nhận role viết hoa (`ADMIN`/`USER`), gửi `Admin` sẽ trả `400`.

## 4. Frontend (`TOEICMaster-FE`)

- **Ngày kiểm tra:** 2026-11-27 · **Nhánh / commit:** `fix/md` @ `06179d9` · Node `24.21.0`, npm `11.19.0`
- Chỉ chạy kiểm tra, **không sửa file nào trong FE** (`git status` sạch sau khi chạy).

**Kết luận FE:** các bước của `npm run check` đều pass, unit test 871/871 pass. Tuy nhiên vẫn còn **issue mở**: CRIT-03 (5 `<dialog open>` ở Writing Admin), MED-16 (`window.confirm` và paste bị chặn âm thầm), và **snapshot OpenAPI của FE lệch so với BE**. E2E pass 66/69; 2 test fail là do lỗi trong test, không phải bug UI.

### 4.1. Bộ kiểm tra chuẩn (FE AGENTS.md)

| Lệnh | Kết quả |
| :--- | :--- |
| `npm run format:check` | PASS |
| `npm run contract:check` | PASS (chỉ so với bản copy của FE, xem 4.2) |
| `npm run lint` (oxlint + guardrails) | PASS: "Guardrails passed (378 production files checked)", nhưng nhờ có baseline allowlist `TODO_WAVE3_BASELINE` |
| `npm run typecheck` | PASS |
| `npm test` (Vitest) | **PASS 871/871** (168 file) |
| `npm run build` | PASS |
| `npm run audit` | PASS (0 vulnerabilities) |

### 4.2. Contract FE ↔ BE — ❌ LỆCH

`TOEICMaster-FE/docs/contracts/openapi.json` **khác** `TOEICMaster-BE/docs/contracts/openapi.json` (581 dòng diff). `contract:check` không phát hiện vì nó chỉ so với snapshot của chính FE.
- **11 operation upload** bên FE vẫn là `application/x-www-form-urlencoded` với schema `IFormFile` (bản cũ), trong khi BE đã chuyển sang `multipart/form-data` + `format: binary` (NEW-MED-06): `admin/exam-media/images`, `admin/exams/import`, `admin/knowledge/media/images`, `admin/lr-exercise-bank/parts/{part}/imports`, `admin/writing/exercises/import`, `admin/writing/exercises/imports/validate`, `admin/writing/media/images`, `admin/writing/tests/import`, `admin/writing/tests/imports/validate`, `profile/avatar`, `users/me/avatar`.
- **4 operation đổi mật khẩu** bên FE thiếu response `429` (MED-14): `POST|PUT /profile/password`, `POST|PUT /users/me/password`.
- **Cách sửa (FE):** `npm run contract:sync -- --source ../TOEICMaster-BE/docs/contracts/openapi.json`, rồi chạy lại `contract:check`, `typecheck` và `test`.

### 4.3. Kết quả từng issue FE

| Issue | Mức | Kết quả | Bằng chứng |
| :--- | :--- | :--- | :--- |
| **CRIT-03** `<dialog open>` ở Writing Admin | CRITICAL | ❌ CÒN MỞ | Vẫn còn **5** `<dialog … open>`: `admin-writing-pages.tsx:285` (form exercise), `:447` (preview), `:528` (import Excel); `admin-writing-tests-live.tsx:370`, `:588`. Guardrail `no-raw-dialog-open` pass chỉ vì baseline cho phép 3 + 2. Chưa chuyển sang `DialogContent`/`ConfirmDialog`. |
| **NEW-HIGH-03** Focus ref của ConfirmDialog Writing | HIGH | ✅ ĐÃ SỬA | `dialog.tsx` có `returnFocusRef`; `writing-attempt-placeholder.tsx:437` truyền `returnFocusRef={submitButtonRef}`. |
| **MED-09** Giới hạn body khi upload qua BFF của Writing | HIGH | ⚠️ MỘT PHẦN | `admin-writing-proxy.ts` đã giới hạn (ảnh 5 MiB, Excel 10 MiB + overhead) qua `readForwardBody` (`speaking/server/upstream`), nhưng **chưa** chuyển sang `shared/server/bff-proxy.ts` như báo cáo yêu cầu; vẫn nằm trong baseline `no-new-legacy-proxy`. `writing-proxy.ts:122` vẫn gọi `fetch` thô (baseline `no-raw-bff-fetch`). |
| **MED-16** `window.confirm` ở Writing Admin | MED | ❌ CÒN MỞ | `admin-writing-tests-live.tsx:740` vẫn dùng `window.confirm(...)`. Speaking cũng còn 4 chỗ (`admin-speaking-content-page.tsx:124`, `speaking-attempt.tsx:123`, `speaking-test-workspace.tsx:283,446`). Tất cả đều nằm trong baseline `no-browser-dialogs`. |
| **MED-16** Gợi ý chính sách paste ở `#writing-answer` | MED | ❌ CÒN MỞ | `writing-attempt-placeholder.tsx:361` có `onPaste={e => e.preventDefault()}` nhưng không có `aria-describedby` hay gợi ý hiển thị gần textarea. Gợi ý "External paste blocked" chỉ có ở trang overview (`writing-test-overview.tsx:253`). |
| **MED-16** Heading nhảy cấp (h1/h2 → h4) trên `/writing` | MED | ⏸ CHƯA XÁC MINH | Trang render qua `ExamLibrary` dùng chung; cần audit DOM live (axe hoặc Playwright), kiểm tra tĩnh không kết luận được. |
| **MED-07** (phần FE) xóa cookie `toeicmaster_session` khi refresh 401 | MED | ⏸ CHƯA XÁC MINH | `app/api/auth/refresh/route.ts` trả `401` nhưng kiểm tra tĩnh không thấy rõ việc xóa cookie; cần test luồng thật. |
| **NEW-LOW-02** Importer Speaking Excel bị bỏ rơi | LOW | ✅ ĐÃ GỠ phía FE | Không còn file `import-test-modal.tsx`; chỉ còn một test proxy (`admin-speaking-proxy.test.ts:164`) gọi `/api/admin/speaking/tests/import`, khớp với việc BE trả `405`. |
| **LOW-07** E2E admin-speaking-tests (trước đây 1/3) | LOW | ✅ PASS | `admin-speaking.spec.ts` pass toàn bộ (gồm focus trap/Escape của builder và overflow trên mobile/tablet). |
| **NEW-LOW-04** Fixture MinIO Writing Part 1 | LOW | ⏸ CHƯA XÁC MINH | Cần MinIO local có seed; không có trong lần chạy này. |

### 4.4. E2E Playwright (`tests/e2e`, 18 spec, 69 test)

Kết quả cuối: **66 passed · 2 failed · 1 skipped** (1.5 phút, Chromium, 4 workers, mock BFF bằng `page.route`, không có backend thật).

| Test fail | Nguyên nhân | Phân loại |
| :--- | :--- | :--- |
| `history-profile-lr.spec.ts:592` (L&R Result/Review) | `getByRole('tab', { name: /Incorrect/ })` khớp 2 tab: "Incorrect (18)" và "Incorrect / Skipped (28)" (`lr-review.tsx:105,109`) → strict mode violation | **Lỗi test** (locator cũ), cần dùng `name: /^Incorrect \(/` hoặc `exact` |
| `history-profile-lr.spec.ts:831` (guest 401 trên `/` mobile) | Test không mock `GET /api/system/ping`; không có backend nên trả `502` → trang hiện "Unable to reach the service" thay vì "Sign in to view your attempt history" | **Lỗi test / phụ thuộc môi trường**, cần mock `/api/system/ping` |

Bị skip: `qa-audit-remediation.spec.ts:449` (cần `ADMIN_PREVIEW=true`).

**Lưu ý khi chạy E2E** (lý do 2 lần chạy đầu fail hàng loạt):
1. Lần 1 (69/69 fail): Playwright `1.65.1` cần `chromium_headless_shell-1255`, máy chỉ có `1254`. Đã chạy `npx playwright install chromium`, chỉ tải vào cache của Playwright, không đổi repo.
2. Lần 2 (35 fail, toàn bộ trang `/admin` và một số trang có session): helper E2E (`admin-writing-helpers.ts`, `learner-writing-helpers.ts`) mã hóa cookie bằng `AUTH_SESSION_SECRET` lấy từ env, nếu không có thì dùng **giá trị ghi cứng**. Còn `next dev` đọc secret từ `.env.local`, nên cookie bị từ chối và trang chuyển về `/login`. Cách chạy đúng: đặt cùng một `AUTH_SESSION_SECRET` ngẫu nhiên cho cả test runner và dev server (`AUTH_SESSION_SECRET=$(node -e '…randomBytes(32)…') npx playwright test`). Đã so hash: giá trị ghi cứng **không** trùng secret trong `.env.local`.
3. CI (`frontend-ci.yml`) **không chạy E2E**; nên cân nhắc thêm job E2E hoặc ghi rõ cách chạy vào README.

Bằng chứng FE: `/tmp/toeicmaster-fe-verify/evidence/` (log của từng lệnh, `openapi-fe-vs-be.diff`, `static-checks.txt`, `e2e-run3.clean.log`, `e2e-history-isolated.log`).

### 4.5. Đề xuất thứ tự xử lý (FE)

1. **P0:** chuyển 5 `<dialog open>` ở Writing Admin sang `DialogContent`/`ConfirmDialog`, rồi giảm baseline `no-raw-dialog-open` của 2 file này về 0 (CRIT-03).
2. **P1:** chạy `contract:sync` từ snapshot của BE (NEW-MED-06, MED-14); thay `window.confirm` ở Writing Admin (MED-16); thêm gợi ý paste có `aria-describedby` ở `#writing-answer`; chuyển proxy upload của Writing sang `bff-proxy` (MED-09).
3. **P2:** sửa 2 test E2E cũ; audit heading `/writing` và luồng xóa cookie khi refresh 401 bằng test live.

## 5. Bằng chứng

Lưu cục bộ tại `/tmp/toeicmaster-be-verify-15100/evidence/` (không commit): log restore/format/build/test, `openapi-live.json`, `10-openapi-checks.txt`, `11-static-checks.txt`, `22-http-probes-final.txt`, `23-high01-demotion.txt`, `24-high01-lock.txt`, `server.log`. Hai file `20-`/`21-` là các lần chạy lỗi do script probe và do rate-limit; đã chạy lại, kết quả hợp lệ nằm ở `22-`, `23-`, `24-`.

Môi trường tạm đã được dọn (0 container verify còn lại, dev server FE cổng 3000 đã tắt). Không có commit hay push nào ở cả 2 repo.
