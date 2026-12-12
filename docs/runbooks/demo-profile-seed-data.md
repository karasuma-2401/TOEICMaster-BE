# CNPMCS-83 Demo Learner Profile Seed

Use this runbook to add repeatable activity for a dedicated demo learner without publishing tests, applying migrations or invoking external AI services.

## Prerequisites and Target Selection

- Use a compatible backend checkout and a PostgreSQL database with all required migrations already applied.
- Publish at least one complete L&R exam revision with 200 questions and a score profile covering both sections, one full 11-question Speaking test, and one full eight-question Writing test with frozen question snapshots.
- For L&R, the seed uses the newest eligible published revision whose real score conversions produce nondecreasing total scores and a higher latest score than earliest score.
- If no eligible revision produces that progression, publish one with a suitable score profile before retrying; the seed writes nothing when it cannot seed the L&R history.
- Check that the published tests' required media already resolves in the intended environment before the demo.
- Use a dedicated test or demo learner email, not a real learner or staff account.
- For an existing account, the role must be `User`, the account must be active, and its email must be verified; the seed leaves all account settings and credentials intact.
- For a new account, supply `DemoProfileSeed__Password` in a private environment file or inject it as a process variable; it is hashed before storage.

For local use, point `TOEICMASTER_SEED_ENV_FILE` to your local backend configuration and confirm `ConnectionStrings__Postgres` targets the intended local database.
For Neon, use a separate private configuration file for the approved demo branch and verify its host, branch and database with the operator before running; never target production.
Do not run migrations as part of this operation or copy a connection string into the command line, this runbook or the bundle.
An explicitly selected file must define a nonblank PostgreSQL connection string using `DATABASE_CONNECTION_STRING`, `ConnectionStrings__Postgres`, or `ConnectionStrings:Postgres`.
The seed stops before accessing PostgreSQL if the selected file has no target or a process variable or command-line argument specifies a different connection string.
Remove conflicting overrides before running the seed.
For non-database settings such as `DemoProfileSeed:*`, command-line arguments still override process variables, which override the selected file.

## Run From the Repository

From the backend root, set `TOEICMASTER_SEED_ENV_FILE` to the absolute path of your configuration file, then run:

```sh
python3 scripts/package-demo-profile-bundle.py --check
dotnet restore TOEICMaster.slnx --locked-mode
dotnet build TOEICMaster.slnx -c Release --no-restore
dotnet run --project src/TOEICMaster.Api -c Release --no-build --no-launch-profile -- --seed-demo-profile
```

Optional settings are `DemoProfileSeed:Email`, `DisplayName`, `TargetScore`, `DatasetPath` and `AnchorUtc`, available through `DemoProfileSeed__<Name>` environment variables or `--DemoProfileSeed:<Name>=<value>` arguments.
Set `AnchorUtc` to an ISO 8601 timestamp with an explicit offset for a reproducible calendar window.
Without an override, the seed uses the bundled metadata and the current UTC clock.
Never pass a password as a CLI argument on a shared machine, where command lines may be recorded or visible to other users.
The result logs the learner UUID and created counts; a rerun with the same keys and learner creates nothing and keeps the existing timestamps.

## Read-Only Verification

Set the expected learner email in `psql` and use the following queries on the same selected database.
The counts below assume a new dedicated demo learner with no unrelated activity.

```sql
\set learner_email 'demo-profile@toeicmaster.example'
SELECT "Id" AS learner_id, "IsActive" AS active, "EmailVerifiedAtUtc" IS NOT NULL AS verified,
       "TargetScore" AS target_score
FROM users WHERE "NormalizedEmail" = upper(:'learner_email') \gset
\echo learner :learner_id active :active verified :verified target :target_score

SELECT a."SubmittedAtUtc", a."TotalScaledScore", count(ans."Id") AS answers
FROM "ExamAttempts" a JOIN "ExamAttemptAnswers" ans ON ans."AttemptId" = a."Id"
WHERE a."UserId" = :'learner_id'::uuid AND a."Status" = 2
GROUP BY a."Id" ORDER BY a."SubmittedAtUtc";

SELECT a.submitted_at_utc, e.estimated_score, count(i.position) AS evaluations
FROM speaking_attempts a JOIN speaking_evaluations e ON e.attempt_id = a.id
JOIN speaking_evaluation_items i ON i.evaluation_id = e.id
WHERE a.owner_user_id = :'learner_id'::uuid AND a.mode = 'FULL' AND e.status = 'COMPLETED'
GROUP BY a.id, e.id ORDER BY a.submitted_at_utc;

SELECT a."SubmittedAtUtc", e."EstimatedScore", count(f."Id") AS feedback_items
FROM writing_attempts a JOIN writing_evaluations e ON e."WritingAttemptId" = a."Id"
JOIN writing_evaluation_feedback f ON f."WritingEvaluationId" = e."Id"
WHERE a."UserId" = :'learner_id'::uuid AND e."Provider" = 'demo-seed'
GROUP BY a."Id", e."Id" ORDER BY a."SubmittedAtUtc";

SELECT count(*) FILTER (WHERE "OwnerUserId" IS NULL) AS built_in_decks,
       count(*) FILTER (WHERE "OwnerUserId" = :'learner_id'::uuid) AS owned_decks
FROM flashcard_decks;
SELECT "Status", count(*) AS cards FROM user_flashcard_progress
WHERE "UserId" = :'learner_id'::uuid GROUP BY "Status" ORDER BY "Status";
SELECT count(*) AS match_records FROM user_flashcard_match_records WHERE "UserId" = :'learner_id'::uuid;
```

Expect six chronological rows per skill, with 200 answers, 11 evaluations, or eight feedback items per respective row.
Expect six built-in decks, two owned decks, progress on 64 cards across all four mastery statuses, and eight match records.
Sign in as the demo learner, open History and confirm all three score charts rise, open a result for each skill, and confirm Flashcards shows the built-in and custom decks.
Writing detail exposes saved answers and feedback; the frozen reference answers are not displayed to learners.

## Recover or Roll Back

Learner-specific changes are committed together; correct the reported prerequisite and rerun after a failure.
The existing built-in flashcard seeder runs separately first and can populate the shared built-ins even if learner seeding fails.
Reruns do not repair or overwrite existing attempts, decks, progress or match records.
For a disposable local or Neon demo branch, prefer restoring its pre-seed checkpoint or recreating the branch.
For a persistent environment, have the database owner review any cleanup using the logged learner UUID and backed-up rows; do not delete an existing learner or shared catalog data to undo a demo seed.

## Package for Google Drive

```sh
python3 scripts/package-demo-profile-bundle.py --package
```

Inspect `outputs/demo-profile-seed/demo-profile-seed.zip` and its `manifest.json` before manually uploading the archive to the [shared demo seed Drive folder](https://drive.google.com/drive/u/1/folders/1hbXnWoL5U5yV3CSNbYBLLS8KDYyb_iDn).
Upload only the generated ZIP, not the parent workspace, logs or environment files.
Recipients can extract it and run the supplied macOS/Linux or PowerShell wrapper against their compatible backend checkout.
