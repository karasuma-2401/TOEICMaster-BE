# L&R practice: transcript translations and browser media CORS

## Existing and new Listening practice data

Collins Part 3–4 practice items use bilingual plain text in the existing `Context` field. The original English transcript is preserved, followed by `Tiếng Việt:` and its full Vietnamese translation. The API shape and database schema are unchanged.

The 42 reviewed translations are embedded from `src/TOEICMaster.Infrastructure/Persistence/Seeders/Data/collins-listening-translations.vi.json`. Each translation is matched by item code and a SHA-256 of the original English text (LF line endings, trimmed). Unknown or edited transcripts are left untouched. Reapplying the repair is idempotent; it does not duplicate translations or change questions, media, answers, or published exam revisions.

New items seeded with `--seed-lr-listening` receive matching translations automatically. To repair an existing configured database, explicitly run:

```powershell
dotnet run --project src/TOEICMaster.Api -c Release -- --seed-lr-translations
```

Use `LrSeed:ActorUserId` to select the active Admin recorded in the update audit. The command reports checked/updated item counts. It updates only matching Collins Part 3–4 exercise-bank contexts in one transaction and advances the item version for concurrency control. It does not apply database migrations or run the full exam seed. Retain a local export of the original contexts when applying to a shared environment.

## R2/MinIO CORS

Browser presigned PUT uploads require a bucket CORS policy in addition to a valid signature. See the [Cloudflare R2 CORS documentation](https://developers.cloudflare.com/r2/buckets/cors/).

`scripts/configure-storage-cors.py` uses the same local `.env` aliases and Python dependencies as `scripts/upload-lr-listening-media.py`. It previews the change by default and preserves existing rules:

```powershell
python scripts/configure-storage-cors.py --bucket exam-media --origin http://localhost:3000 --origin http://127.0.0.1:3000
```

After reviewing the preview, apply it with a new backup path outside Git:

```powershell
python scripts/configure-storage-cors.py --bucket exam-media --origin http://localhost:3000 --origin http://127.0.0.1:3000 --apply --backup-file <LOCAL_BACKUP_PATH>
```

The added rule allows only the specified origins, `GET`/`HEAD`/`PUT`, `Content-Type`/`Range`, and exposes `ETag`. Add a deployment origin explicitly when needed; origins must include the scheme and must not have paths or wildcards. The script does not make the bucket public. It reads back the policy after applying, is idempotent, and refuses to overwrite a backup. CORS changes can take a short time to propagate.

To restore the previous policy, explicitly run:

```powershell
python scripts/configure-storage-cors.py --bucket exam-media --restore-from <LOCAL_BACKUP_PATH>
```

The backup contains only the bucket name and CORS rules, without storage credentials. Restore removes the CORS configuration if the bucket previously had none.

## Regression checks

- Run `python -m unittest discover -s scripts -p test_configure_storage_cors.py` and the standard backend checks.
- Run the frontend `npm run check`; A–B tests cover marker validation, range repetition, clearing/reloading, and playback errors.
- With real services, verify browser upload intent → R2 PUT → complete for both MP3 and image, successful Publish/Fork on a QA draft, actual A–B playback wrapping, and full bilingual transcript text on Parts 3 and 4.
