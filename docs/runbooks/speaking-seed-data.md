# Speaking Seed Data Runbook

How to load the TOEIC Speaking datasets in [`seed-data/speaking`](../../seed-data/speaking/README.md) into a TOEICMaster environment.

Merging the PR that adds this data **does not change any database**. Nothing runs at startup, and there is no migration or SQL. The data reaches a database only when someone runs `scripts/seed-speaking-data.py` against a backend.

## 1. What Gets Loaded

| Item | Count | Codes | Initial status |
| --- | --- | --- | --- |
| Full tests, DIRECT mode, 11 questions each | 3 | `SPK-TEST-01` ... `SPK-TEST-03` | Draft, or Published with `--publish` |
| Practice exercises | 23 (P1 ×5, P2 ×6, P3 ×4, P4 ×4, P5 ×4) | `SPK-PB-P1-01` ... `SPK-PB-P5-04` | Published |
| Part 2 images (JPEG, ≤0.5 MB each) | 12 | uploaded to MinIO as `speaking_media_assets` | n/a |

The script calls the Admin API, so every item passes the same validators and publish rules as the Admin UI:
- field lengths;
- 2/2/1/1/1 content groups per test;
- no duplicate text or image within a test (ADR-002);
- JPEG/PNG images up to 5 MiB.

## 2. Prerequisites

1. The backend is running and points at the target database, for example `docker compose up -d` (API on `http://localhost:5287`).
2. You have an account with the **Admin** role. If needed, run the bootstrap seed with `--seed-admin` (see `.env.example`).
3. Python 3.10+ is installed. The script needs no packages beyond the standard library.
4. **MinIO location:** images are stored in the MinIO of the backend that the script calls, while the database may be shared (Neon). Seed from the environment whose MinIO the team uses. Otherwise other machines will see the Part 2 rows, but the images will not load.

## 3. Steps

Run everything from the repository root.

```sh
# 1. Validate the files (no network)
python3 scripts/seed-speaking-data.py --check

# 2. Load the data: practice exercises are Published, tests stay Draft
export SPEAKING_ADMIN_EMAIL=<admin email>        # the password is prompted
python3 scripts/seed-speaking-data.py --base-url http://localhost:5287 \
  --image-asset-map ~/speaking-seed-assets.json

# 3. Review the tests in the Admin UI: /admin/tests/speaking

# 4. Publish the tests (in the UI, or by re-running with --publish)
python3 scripts/seed-speaking-data.py --base-url http://localhost:5287 --publish \
  --image-asset-map ~/speaking-seed-assets.json
```

- `--image-asset-map` records the uploaded asset ids outside the repository, so a re-run reuses them. Never commit that file: the ids only exist in one environment.
- `--only tests` or `--only bank` limits the run to one dataset.
- Re-running is safe, and it creates or updates, never deletes:
  - a missing code is created;
  - an existing code keeps its data, except Part 2 images. The script compares the stored image with the file in `seed-data/speaking/images` by SHA-256. If they differ, it uploads the file and attaches it to the practice exercise or Draft test.
  - a Published test cannot be edited (rule I1). The script prints a `WARNING` and lists it at the end; it is left unchanged.
  - an existing Draft test is published when `--publish` is given.
- `--image-asset-map` entries are reused only while the stored image still matches the file.

## 4. Verify

| Check | Expected |
| --- | --- |
| Script summary line | +23 exercises and +3 tests compared with before |
| Learner `/speaking` | 3 tests, 11 questions each |
| Learner `/speaking/parts/1` ... `/5` | 5 / 6 / 4 / 4 / 4 practice exercises |
| Questions 3-4 of each test | images display |

## 5. Rollback

| Data | How |
| --- | --- |
| Draft test | `DELETE /api/v1/admin/speaking/tests/{id}?version=` or delete it in the Admin UI |
| Published test | cannot be deleted (rule I1); use Clone to make a corrected Draft |
| Practice exercise | Archive (`DELETE /api/v1/admin/speaking/exercises/{id}?version=`); the data is kept |

Publish the tests only after reviewing them: a Published test cannot be edited or deleted.

## 6. Troubleshooting

| Message | Cause / Fix |
| --- | --- |
| `Cannot reach ...` | the backend is not running; check `GET /health/live` |
| `HTTP 401` / `403` | wrong credentials / the account is not an Admin |
| `HTTP 409` | the code is already used by a different item |
| `HTTP 422` on publish | publish requirements not met; the response lists every error by key |
| Part 2 image missing on another machine | the image lives in a different MinIO (see Prerequisites §4) |

## 7. Verification Done Before Handover

The script was run end to end against a throwaway PostgreSQL database built from this repository's migrations (latest: `20261130053205_AddAiUsageLogs`, the same as the shared database):
- **Run 1:** 23 exercises and 3 Draft tests created.
- **Run 2 (`--publish`):** all 3 tests published.
- **Run 3:** all 26 items skipped.
- **Learner side:** an 11-question FULL attempt started for each test, and a practice attempt started for each Part.
- **MinIO not covered:** MinIO was not available on the verification machine, so image metadata was registered directly and the real image upload was not exercised. Check Part 2 images on the first real run.

The dataset codes, texts and image hashes were also compared, read-only, with the shared database: no conflicts.
