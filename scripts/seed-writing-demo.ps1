param(
    [string]$BaseUrl = 'http://localhost:5287',
    [Parameter(Mandatory = $true)][pscredential]$Credential,
    [string]$BundleDirectory = (Join-Path $PSScriptRoot "../outputs/writing-seed")
)

$ErrorActionPreference = 'Stop'
$base = $BaseUrl.TrimEnd('/')
$auth = Invoke-RestMethod -Method Post -Uri "$base/api/v1/auth/login" -ContentType 'application/json; charset=utf-8' -Body (@{
    email = $Credential.UserName
    password = $Credential.GetNetworkCredential().Password
} | ConvertTo-Json)
$headers = @{ Authorization = "Bearer $($auth.accessToken)" }
$admin = "$base/api/v1/admin/writing"

function Invoke-SeedPost($path, $body) {
    Invoke-RestMethod -Method Post -Uri "$admin/$path" -Headers $headers -ContentType 'application/json; charset=utf-8' -Body ($body | ConvertTo-Json -Depth 20) -TimeoutSec 60
}

function Find-SeedItem($collection, $code) {
    $page = Invoke-RestMethod -Uri "$admin/${collection}?query=$code&pageNumber=1&pageSize=20" -Headers $headers -TimeoutSec 60
    @($page.items | Where-Object { $_.code -eq $code }) | Select-Object -First 1
}

$testCode = 'DEMO-WRITING-001'
$existingTest = Find-SeedItem 'tests' $testCode
$existingExercises = @{}
for ($i = 1; $i -le 8; $i++) {
    $code = 'DEMO-WRITING-EX-{0:D2}' -f $i
    $existingExercises[$code] = Find-SeedItem 'exercises' $code
}

# Resolve UUIDs on the target server and check every photo before writing anything.
$dataset = Get-Content -LiteralPath (Join-Path $BundleDirectory 'writing-dataset.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$photos = foreach ($i in 1..5) {
    $code = 'WRT-C81-T01-P1-{0:D2}' -f $i
    $key = 'seed/toeic-writing/cnpmcs-81/WRT-C81-P1-{0:D2}.jpg' -f $i
    $question = @($dataset.tests.questions | Where-Object { $_.code -eq $code -and $_.imageObjectKey -ceq $key })
    $media = @($dataset.media | Where-Object { $_.objectKey -ceq $key })
    if ($question.Count -ne 1 -or $media.Count -ne 1) {
        throw "Invalid CNPMCS-81 mapping for $code in writing-dataset.json."
    }
    $source = Find-SeedItem 'exercises' $code
    if ($source.part -ne 1 -or -not $source.imageAssetId) {
        throw "Missing $code or its image. Seed CNPMCS-81 first (docs/runbooks/writing-seed-data.md)."
    }
    $image = Invoke-WebRequest -UseBasicParsing -Uri "$admin/media/$($source.imageAssetId)" -Headers $headers -TimeoutSec 30
    $hash = Get-FileHash -InputStream $image.RawContentStream -Algorithm SHA256
    if ($hash.Hash -ne $media[0].sha256) { throw "Image for $code does not match $key." }
    @{ assetId = $source.imageAssetId; question = $question[0] }
}

$inputs = @()
for ($i = 1; $i -le 8; $i++) {
    $part = if ($i -le 5) { 1 } elseif ($i -le 7) { 2 } else { 3 }
    $input = @{
        part = $part; code = ('DEMO-WRITING-EX-{0:D2}' -f $i); topic = 'Demo - Workplace'
        difficulty = 'MEDIUM'; status = 'PUBLISHED'; rubricNotes = ''; modelAnswer = ''
    }
    if ($part -eq 1) {
        $photo = $photos[$i - 1]
        $input.imageAssetId = $photo.assetId
        foreach ($field in 'imageAlt', 'keywordOne', 'keywordTwo', 'rubricNotes', 'modelAnswer', 'difficulty') {
            $input[$field] = $photo.question.$field
        }
    } elseif ($part -eq 2) {
        $input.sender = if ($i -eq 6) { 'Morgan Lee' } else { 'Alex Chen' }
        $input.recipient = 'Office coordinator'
        $input.subject = if ($i -eq 6) { 'Planning a team meeting' } else { 'Training workshop' }
        $input.emailBody = if ($i -eq 6) { 'Our team needs to meet next week. Could you help us choose a time and a room?' } else { 'I am interested in the training workshop next month. Please send me more information.' }
        $input.directions = if ($i -eq 6) { 'Reply to the email. Suggest a meeting time and ask two questions about the meeting.' } else { 'Reply to the email. Provide two details about the workshop and ask one question.' }
    } else {
        $input.prompt = 'Do you agree or disagree that employees work more effectively when they can choose where they work? Give reasons and examples to support your opinion.'
        $input.minimumWordCount = 300
        $input.outline = ''
    }
    $inputs += $input
    if (-not $existingExercises[$input.code]) {
        $created = Invoke-SeedPost 'exercises' $input
        Write-Host "Created exercise $($created.code)."
    } elseif ($part -eq 1 -and $existingExercises[$input.code].status -eq 'PUBLISHED' -and
              $existingExercises[$input.code].imageAssetId -ne $input.imageAssetId) {
        $existing = $existingExercises[$input.code]
        $updated = Invoke-RestMethod -Method Put -Uri "$admin/exercises/$($existing.id)" -Headers $headers -ContentType 'application/json; charset=utf-8' -Body (@{
            version = $existing.version
            exercise = $input
        } | ConvertTo-Json -Depth 20) -TimeoutSec 60
        Write-Host "Updated CNPMCS-81 photo and prompt on exercise $($updated.code)."
    } else {
        Write-Host "Exercise $($input.code) already exists; keeping existing."
    }
}

if (-not $existingTest) {
    $questions = for ($i = 0; $i -lt $inputs.Count; $i++) {
        $content = $inputs[$i].Clone()
        $content.code = 'DEMO-WRITING-TEST-Q{0:D2}' -f ($i + 1)
        $sequence = if ($i -lt 5) { $i + 1 } elseif ($i -lt 7) { $i - 4 } else { 1 }
        @{ part = $content.part; sequenceNumber = $sequence; exerciseId = $null; content = $content }
    }
    $existingTest = Invoke-SeedPost 'tests' @{
        code = $testCode; title = 'Sample Writing Test - Workplace'
        description = 'Sample data for testing; not an official exam.'; questions = @($questions)
    }
    $published = Invoke-SeedPost "tests/$($existingTest.id)/publish" @{ version = $existingTest.version }
    Write-Host "Published test $($published.code)."
} else {
    Write-Host "Keeping existing $($existingTest.status) test $testCode. Review legacy snapshots separately."
}
