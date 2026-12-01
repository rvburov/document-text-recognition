<#
  Exercises the published Windows app's read-only quality CLI with committed synthetic PDFs.
  The workbook is deliberately not reviewed: this smoke must not invent accuracy or training labels.
#>
param(
  [Parameter(Mandatory = $true)][string]$PublishedDirectory,
  [string]$SamplesDirectory,
  [Parameter(Mandatory = $true)][string]$ReportsDirectory
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $SamplesDirectory) { $SamplesDirectory = Join-Path $root 'docs\test-samples' }
$published = (Resolve-Path -LiteralPath $PublishedDirectory).Path
$samples = (Resolve-Path -LiteralPath $SamplesDirectory).Path
$reports = [IO.Path]::GetFullPath($ReportsDirectory)
if (Test-Path -LiteralPath $reports) { throw 'Choose a new directory for the quality CLI smoke reports.' }
New-Item -ItemType Directory -Path $reports | Out-Null

function Require([bool]$Condition, [string]$Message) {
  if (-not $Condition) { throw $Message }
}

function Snapshot([string]$Folder) {
  [ordered]@{
    Files = @(Get-ChildItem -LiteralPath $Folder -File -Recurse | Sort-Object FullName | ForEach-Object {
      [ordered]@{
        Path = [IO.Path]::GetRelativePath($Folder, $_.FullName).Replace('\', '/')
        Bytes = $_.Length
        Sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
      }
    })
    Directories = @(Get-ChildItem -LiteralPath $Folder -Directory -Recurse | Sort-Object FullName | ForEach-Object {
      [IO.Path]::GetRelativePath($Folder, $_.FullName).Replace('\', '/')
    })
  }
}

function InputSnapshots {
  [ordered]@{
    CommittedScans = Snapshot (Join-Path $samples 'scans')
    CommittedTemplates = Snapshot (Join-Path $samples 'templates')
    ScansPassedToApp = Snapshot $scans
    TemplatesPassedToApp = Snapshot $templates
  }
}

function Quote-NativeArgument([string]$Value) {
  # Start-Process joins ArgumentList itself; quote each Windows argv element explicitly.
  $escaped = $Value -replace '(\\*)"', '$1$1\"'
  $escaped = $escaped -replace '(\\+)$', '$1$1'
  '"' + $escaped + '"'
}

function Invoke-Quality([string]$Label, [string[]]$Arguments) {
  $stdout = Join-Path $reports "$Label.stdout.log"
  $stderr = Join-Path $reports "$Label.stderr.log"
  $argumentLine = ($Arguments | ForEach-Object { Quote-NativeArgument $_ }) -join ' '
  $process = Start-Process -FilePath $exe -ArgumentList $argumentLine -WorkingDirectory $app `
    -Wait -PassThru -NoNewWindow -RedirectStandardOutput $stdout -RedirectStandardError $stderr
  if ($process.ExitCode -ne 0) {
    Get-Content -LiteralPath $stdout, $stderr -Tail 30 -ErrorAction SilentlyContinue | Write-Host
    throw "Published $Label CLI failed with exit code $($process.ExitCode)."
  }
  Write-Host "Published $Label CLI completed successfully."
  [ordered]@{
    Arguments = $Arguments
    ExitCode = $process.ExitCode
    StdoutBytes = (Get-Item -LiteralPath $stdout).Length
    StderrBytes = (Get-Item -LiteralPath $stderr).Length
  }
}

function EntryHash($Entry) {
  $stream = $Entry.Open()
  try { [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) }
  finally { $stream.Dispose() }
}

$work = Join-Path ([IO.Path]::GetTempPath()) ('Проверка качества CLI ' + [guid]::NewGuid().ToString('N'))
$app = Join-Path $work 'Программа с пробелами'
$scans = Join-Path $work 'Исходные сканы'
$nested = Join-Path $scans 'Вложенная папка'
$templates = Join-Path $work 'Шаблоны'
$report = Join-Path $reports 'Отчёт проверки'
$before = $null
try {
  New-Item -ItemType Directory -Path $app, $nested, $templates -Force | Out-Null
  Get-ChildItem -LiteralPath $published -Force | Copy-Item -Destination $app -Recurse -Force
  Get-ChildItem -LiteralPath (Join-Path $samples 'templates') -Force | Copy-Item -Destination $templates -Recurse -Force
  $exe = Join-Path $app 'DocumentTextRecognition.exe'
  Require (Test-Path -LiteralPath $exe -PathType Leaf) 'The published application executable is missing.'
  $core = Join-Path $app 'DocumentTextRecognition.Core.dll'
  $coreHash = (Get-FileHash -LiteralPath $core -Algorithm SHA256).Hash
  Require ($coreHash -eq (Get-FileHash -LiteralPath (Join-Path $published 'DocumentTextRecognition.Core.dll') -Algorithm SHA256).Hash) 'The smoke must use the published Core.'

  $truth = Get-Content -LiteralPath (Join-Path $samples 'verification.json') -Raw -Encoding utf8 | ConvertFrom-Json
  $expected = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
  $fixtures = @(
    @{ Source = 'scans/01-specification-a4.pdf'; Name = '01 Спецификация.pdf' },
    @{ Source = 'scans/02-assembly-a4.pdf'; Name = '02 Чертёж.pdf' },
    @{ Source = 'scans/03-schematic-a4.pdf'; Name = '03 Схема.pdf' }
  )
  foreach ($fixture in $fixtures) {
    $sample = @($truth.Samples | Where-Object { $_.File -ceq $fixture.Source })
    Require ($sample.Count -eq 1 -and $sample[0].RecognitionRequired) "Missing committed positive fixture $($fixture.Source)."
    $source = Join-Path $samples $fixture.Source
    $copy = Join-Path $nested $fixture.Name
    Copy-Item -LiteralPath $source -Destination $copy
    $relative = [IO.Path]::GetRelativePath($scans, $copy).Replace('\', '/')
    $expected.Add($relative, @{ Name = $sample[0].ExpectedName; Sha256 = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash })
  }
  $before = InputSnapshots
  $before | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $reports 'inputs-before.json') -Encoding utf8

  $auditCommand = Invoke-Quality 'audit' @('--quality-audit', $scans, $templates, $report, '--recursive', '--crops', '--limit', '2', '--workers', '2')
  foreach ($name in @('run.json', 'files.jsonl', 'Проверка.xlsx')) {
    Require ((Get-Item -LiteralPath (Join-Path $report $name)).Length -gt 0) "The audit did not produce $name."
  }
  $run = Get-Content -LiteralPath (Join-Path $report 'run.json') -Raw -Encoding utf8 | ConvertFrom-Json
  Require ($run.schemaVersion -eq 1 -and -not [string]::IsNullOrWhiteSpace($run.runId) -and $run.state -ceq 'completed') 'Audit did not record a completed versioned run.'
  Require ($run.found -eq 3 -and $run.selected -eq 2 -and $run.processed -eq 2 -and $run.workers -eq 2 -and $run.includesCrops) 'Recursive discovery, limit, worker count or crop flag was not applied.'
  Require ($null -eq $run.problem) "Audit run failed: $($run.problem)"
  $rows = @(Get-Content -LiteralPath (Join-Path $report 'files.jsonl') -Encoding utf8 | ForEach-Object {
    Require (-not [string]::IsNullOrWhiteSpace($_)) 'The audit journal contains an empty row.'
    $_ | ConvertFrom-Json
  })
  Require ($rows.Count -eq 2) 'Expected exactly two JSONL records.'
  $ids = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
  $paths = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
  $cropCount = 0
  foreach ($row in $rows) {
    Require (-not [string]::IsNullOrWhiteSpace($row.id) -and $ids.Add($row.id)) 'The journal has an empty or duplicate ID.'
    $relative = ([string]$row.relativePath).Replace('\', '/')
    Require ($expected.ContainsKey($relative) -and $paths.Add($relative)) 'The journal has an unknown or duplicate input path.'
    Require ($row.sha256 -match '^[0-9a-fA-F]{64}$' -and $row.sha256 -eq $expected[$relative].Sha256 -and $row.sha256After -eq $row.sha256) 'A recorded source hash is missing or changed.'
    Require (-not [string]::IsNullOrWhiteSpace($row.status) -and $row.suggestedName -ceq $expected[$relative].Name) 'The committed positive PDF did not produce its expected proposal.'
    Require ($row.trace.tesseractReads -gt 0 -and $row.trace.paddleReads -gt 0) 'The raster PDF was not read by both actual OCR engines.'
    Require (@($row.diagnostics).Count -gt 0) 'The audit lost its diagnostic journal.'
    foreach ($diagnostic in $row.diagnostics) {
      if ($null -eq $diagnostic.crop) { continue }
      $crop = $diagnostic.crop
      Require ($crop.file -cmatch '^crops/[a-zA-Z0-9_./-]+\.png$' -and $crop.sha256 -match '^[0-9a-fA-F]{64}$') 'Invalid crop reference in the audit journal.'
      $cropPath = [IO.Path]::GetFullPath((Join-Path $report $crop.file))
      Require ($cropPath.StartsWith($report + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) 'The crop escaped its report directory.'
      Require ((Get-FileHash -LiteralPath $cropPath -Algorithm SHA256).Hash -eq $crop.sha256) 'A diagnostic crop does not match its recorded SHA-256.'
      $bytes = [IO.File]::ReadAllBytes($cropPath)
      Require ($bytes.Length -ge 8 -and [Convert]::ToHexString([byte[]]($bytes[0..7])) -ceq '89504E470D0A1A0A') 'A saved field crop is not a PNG.'
      $cropCount++
    }
  }
  Require ($cropCount -ge 2) 'The --crops audit did not save its field images.'
  $workbook = Join-Path $report 'Проверка.xlsx'
  $book = [IO.Compression.ZipFile]::OpenRead($workbook)
  try {
    Require ($null -ne $book.GetEntry('[Content_Types].xml') -and $null -ne $book.GetEntry('xl/workbook.xml') -and @($book.Entries | Where-Object FullName -Like 'xl/worksheets/sheet*.xml').Count -gt 0) 'The review workbook is not a readable XLSX.'
  }
  finally { $book.Dispose() }
  $auditFiles = @(Get-ChildItem -LiteralPath $report -File -Recurse | ForEach-Object {
    @{ Path = $_.FullName; Sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }
  })

  $scoreCommand = Invoke-Quality 'score' @('--quality-score', $report, $workbook)
  $quality = Get-Content -LiteralPath (Join-Path $report 'quality.json') -Raw -Encoding utf8 | ConvertFrom-Json
  Require ($quality.runId -ceq $run.runId -and $quality.runState -ceq 'completed' -and $quality.partial -eq $false -and $quality.files -eq 2) 'Score does not refer to the completed audit.'
  Require ($quality.reviewed -eq 0 -and $quality.unreviewed -eq 2 -and $quality.correct -eq 0 -and $quality.wrong -eq 0 -and $quality.refused -eq 0 -and $quality.feedbackSamples -eq 0 -and $quality.withProposal -eq 2 -and $quality.proposalRate -eq 1) 'An untouched workbook must count proposals without creating reviewed results or training labels.'
  Require ($quality.PSObject.Properties.Name -contains 'exactRate' -and $quality.PSObject.Properties.Name -contains 'precision' -and $null -eq $quality.exactRate -and $null -eq $quality.precision) 'Unreviewed data must not be reported as measured accuracy.'
  $feedback = Join-Path $report 'feedback.jsonl'
  if (Test-Path -LiteralPath $feedback) {
    Require ([string]::IsNullOrWhiteSpace([IO.File]::ReadAllText($feedback))) 'The untouched review unexpectedly exported training examples.'
  }
  foreach ($file in $auditFiles) {
    Require ((Get-FileHash -LiteralPath $file.Path -Algorithm SHA256).Hash -eq $file.Sha256) 'Scoring modified audit evidence or the original workbook.'
  }
  $archive = [IO.Compression.ZipFile]::OpenRead((Join-Path $report 'Для анализа.zip'))
  try {
    $archiveEntries = @($archive.Entries | ForEach-Object FullName | Sort-Object)
    $requiredEntries = @('run.json', 'files.jsonl', 'templates.json', 'audit.log', 'quality.json', 'Проверка.xlsx') | Sort-Object
    Require (($archiveEntries -join "`n") -ceq ($requiredEntries -join "`n")) 'The unreviewed archive must contain exactly its report files, without source PDFs or unverified crops.'
    foreach ($name in $requiredEntries) {
      Require ((EntryHash ($archive.GetEntry($name))) -eq (Get-FileHash -LiteralPath (Join-Path $report $name) -Algorithm SHA256).Hash) "Archive entry $name differs from the report."
    }
  }
  finally { $archive.Dispose() }
  $after = InputSnapshots
  Require (($before | ConvertTo-Json -Depth 8 -Compress) -ceq ($after | ConvertTo-Json -Depth 8 -Compress)) 'The quality commands changed scan or template files/directories.'
  [ordered]@{
    Passed = $true; PublishedSource = $published; CoreSha256 = $coreHash; CheckedCyrillicPath = $work
    RunId = $run.runId; Found = $run.found; Processed = $rows.Count; SavedCrops = $cropCount
    ReadOnlyPassed = $true; Score = $quality; ArchiveEntries = $archiveEntries
    AuditCommand = $auditCommand; ScoreCommand = $scoreCommand
  } | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $reports 'summary.json') -Encoding utf8
  Write-Host "Published quality audit/score smoke passed; reports: $reports"
}
finally {
  try {
    if ($null -ne $before) {
      $after = InputSnapshots
      $after | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $reports 'inputs-after.json') -Encoding utf8
      Require (($before | ConvertTo-Json -Depth 8 -Compress) -ceq ($after | ConvertTo-Json -Depth 8 -Compress)) 'The CLI changed original or copied scan/template inputs.'
    }
  }
  finally { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue }
}
