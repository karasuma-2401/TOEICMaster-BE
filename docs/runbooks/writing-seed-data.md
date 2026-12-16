# CNPMCS-81 Writing datasets and Practice Bank

The local bundle contains three original TOEIC-style tests (`WRT-C81-TEST-01` through `03`). Each has five picture-sentence tasks, two email replies and one opinion essay. The 24 questions also populate the independent, published Practice Bank (15/6/3). All tasks include rubric notes and model answers; essay models exceed the 300-word target. These are practice materials, not official ETS tests.

## New database checklist

1. Apply the application migrations and provision an active Admin using the normal environment setup. The Writing seed does neither.
2. Use the target database and R2 settings in the same environment file. If the 15 photos already exist in R2, skip the upload. The .NET seed reads only `writing-dataset.json` from the bundle and verifies every R2 photo before writing to PostgreSQL.
3. Run `--seed-writing` below. Expect 15 media registrations, 24 practice items and 3 tests on a fresh database. A repeat with identical data should create zero of each. Use the newly generated `resolved-tests.json` for this database. Never copy media UUIDs from another database.
4. Skip `scripts/seed-writing-demo.ps1` for production. It adds duplicate practice content for manual testing only. It requires the main seed first and uses the first test's five verified photos. Pass `-BundleDirectory` if the bundle is outside `outputs/writing-seed`. Existing published tests retain their original snapshots.

## Bundle and storage

Download the [Writing seed bundle](https://drive.google.com/file/d/1j7cIYLTvl5rEUsnJMT1bQBRw3ep09USq/view) from the team's [Writing tests Drive folder](https://drive.google.com/drive/folders/1qJME4mHdyvIeSXBF7zLK4Qa-aV4hxzcX) and extract it into `outputs/writing-seed/` (gitignored), or another local directory. The folder contains `writing-dataset.json`, `images/`, photo attribution and checksums, and six `.xlsx` workbooks. Never commit photos, workbooks, bundle archives, receipts, credentials, or `.env` files. Seed records contain `seed/toeic-writing/cnpmcs-81/*.jpg` object keys, never media bytes or expiring URLs.

Photos are reused without modification under the individual licenses documented in `media-manifest.json`. Keep that manifest with redistributed images. Each question's image description also includes the photographer and license credit.

Writing uses the private **writing-images** bucket, independently of the L&R `exam-media` bucket. Configure R2 in `.env` using `Minio__Endpoint`, `Minio__UseSsl`, `MINIO_ROOT_USER` and `MINIO_ROOT_PASSWORD` (the uploader also supports the aliases used by `upload-lr-listening-media.py`). No public bucket access is required.

## Validate and upload

```powershell
python scripts/seed-writing-data.py --bundle-dir outputs/writing-seed --check

# Same Python dependencies as the Listening media uploader.
python -m pip install boto3 python-dotenv
python scripts/seed-writing-data.py --bundle-dir outputs/writing-seed --env-file .env --upload
```

Upload creates `writing-images` if absent. It checks all 15 objects by SHA-256, size and MIME type. It reuses matching objects and refuses to overwrite an existing object with different content. Uploads do not write database rows.

## Seed the explicitly selected database

Confirm that the database in the selected `.env` is the intended destination and already has the Writing schema. This command does not apply migrations or seed unrelated features.

```powershell
dotnet restore TOEICMaster.slnx --locked-mode
dotnet build TOEICMaster.slnx -c Release --no-restore

# Optional: explicitly select an env file and attribution administrator.
$env:TOEICMASTER_SEED_ENV_FILE = 'C:\path\to\.env'
# $env:WritingSeed__ActorUserId = '<active-admin-uuid>'

$bundlePath = (Resolve-Path outputs/writing-seed).Path
dotnet run --project src/TOEICMaster.Api -c Release --no-build --no-launch-profile -- `
  --seed-writing "--WritingSeed:BundleDirectory=$bundlePath"
```

Without `WritingSeed:ActorUserId`, the oldest active administrator is selected, consistent with the Listening seeder. No account is created or modified. The seed validates all media before opening a database transaction, then takes a PostgreSQL advisory transaction lock. Media registration, 24 Practice items and three test publications go through one transaction, using the existing application commands/validators for content and publishing. Tests contain independent snapshots with `exerciseId: null`.

Re-running with the same bundle creates zero additional records. Existing content is checked; a different or archived item/test causes an error and transaction rollback. The tool never replaces published content. A failed seed rolls back database changes; already uploaded R2 objects remain available for a retry.

The command writes `resolved-tests.json` in the bundle folder. It contains the actual media UUIDs for this database, not credentials. Generate the import workbooks afterward:

```powershell
# Use the artifact-tool runtime configured in Codex, or an available installation.
$env:ARTIFACT_TOOL_NODE_MODULES = '<bundled-node_modules-path>'
node scripts/build-writing-workbooks.mjs outputs/writing-seed
```

The three test workbooks use exactly `Manifest`, `Part1`, `Part2`, `Part3`, with global question numbers 1–5, 6–7 and 8. The three Practice Bank workbooks use one sheet each with all mandatory Part-specific import columns. Importing these workbooks again into the seeded database correctly reports duplicate codes. For another database, run the seed first and regenerate workbooks with that database's media UUIDs.

## Verify and recover

```sql
SELECT "Code", "Status" FROM writing_tests
WHERE "Code" LIKE 'WRT-C81-TEST-%' ORDER BY "Code";

SELECT t."Code", q."Part", COUNT(*) FROM writing_tests t
JOIN writing_test_questions q ON q."WritingTestId" = t."Id"
WHERE t."Code" LIKE 'WRT-C81-TEST-%'
GROUP BY t."Code", q."Part" ORDER BY t."Code", q."Part";

SELECT "Part", COUNT(*) FROM writing_exercises
WHERE "Code" LIKE 'WRT-C81-T%' AND "Status" = 2
GROUP BY "Part" ORDER BY "Part";
```

Expected: three published tests, each with 5/2/1 questions; 15/6/3 published bank items; 15 Writing media objects. Test status `2` means Published. Use the learner library and a new attempt to confirm images render and model answers are withheld until the appropriate review flow. To withdraw this dataset, archive its three tests and 24 exercises using Admin operations. Preserve historical attempts and referenced media; do not delete tables or shared bucket contents.
