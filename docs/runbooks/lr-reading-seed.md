# TOEIC L&R Practice Test 01 seed

The original Reading dataset contains Q101–200 with answer keys and Vietnamese explanations. Part 5 has 30 questions, Part 6 has 16, and Part 7 has 54. The passages are text. Cloudflare R2 stores the versioned dataset in bucket `exam-media` at key `seed/toeic-lr/reading-v1.json`.

The seed command accepts an active admin user ID via `LrSeed__ActorUserId` and reads the database and MinIO/R2 settings from the application's configuration. Set `TOEICMASTER_SEED_ENV_FILE` to load an environment file from outside the repository. Environment variables such as `ConnectionStrings__Postgres` override settings from that file.

```powershell
$env:TOEICMASTER_SEED_ENV_FILE = "C:/path/to/.env"
$env:ConnectionStrings__Postgres = "<target database connection>"
$env:LrSeed__ActorUserId = "<active admin user ID>"
dotnet run --project src/TOEICMaster.Api --no-launch-profile -- --seed-lr-reading
```

The command above creates 49 published Reading Practice items containing 100 questions, with one item per exam block. It can also merge Reading with an existing Listening revision in the target database. Set `LrSeed__ListeningRevisionId` to the revision with Q1–100 and run the same command.

```powershell
$env:LrSeed__ListeningRevisionId = "<revision ID with Listening Q1–100>"
dotnet run --project src/TOEICMaster.Api --no-launch-profile -- --seed-lr-reading
```

The source Listening revision needs a complete score profile, playable R2 audio for every Listening block, Part 1 pictures, and any additional assets required by its questions. The seed checks that the registered Listening asset keys exist in R2. Practice accepts one image per block. Existing R2 media keys are reused for the exam and resolved to signed URLs for learners.

A successful merge publishes the 200-question exam as `TOEIC-LR-PRACTICE-01` and creates the corresponding 54 Listening Practice items, bringing the combined Practice bank to 103 items. The seed builds separate question records for the exam and Practice. Repeating the command preserves the published exam and existing Practice items.
