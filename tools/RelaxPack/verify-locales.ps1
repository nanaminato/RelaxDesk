param([string] $Root = $PSScriptRoot)

$ErrorActionPreference = 'Stop'
foreach ($project in 'Localization', 'Studio') {
    $reference = $null
    foreach ($language in 'en-US', 'zh-CN', 'zh-TW', 'ja-JP') {
        $path = Join-Path $Root "src/RelaxPack.$project/Locales/$language.json"
        $messages = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
        $document = [Text.Json.JsonDocument]::Parse([IO.File]::ReadAllText($path))
        try {
            foreach ($property in $document.RootElement.EnumerateObject()) {
                $value = $property.Value.GetString()
                if ([string]::IsNullOrWhiteSpace($value) -or !$messages.TryAdd($property.Name, $value)) {
                    throw "Empty or duplicate message '$($property.Name)' in $path."
                }
            }
        } finally {
            $document.Dispose()
        }
        if ($null -eq $reference) {
            $reference = $messages
            continue
        }
        if ($messages.Count -ne $reference.Count) { throw "Unexpected message count in $path." }
        foreach ($key in $reference.Keys) {
            if (!$messages.ContainsKey($key)) { throw "Missing message '$key' in $path." }
            $expected = @([regex]::Matches($reference[$key], '(?<!\{)\{(\d+)[,}:]') |
                ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique)
            $actual = @([regex]::Matches($messages[$key], '(?<!\{)\{(\d+)[,}:]') |
                ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique)
            if (($expected -join ',') -cne ($actual -join ',')) {
                throw "Placeholder mismatch for '$key' in $path."
            }
            if ($project -eq 'Studio' -and $expected.Count) {
                $maxIndex = ($expected | ForEach-Object { [int]$_ } | Measure-Object -Maximum).Maximum
                [void][string]::Format($messages[$key], [object[]]::new($maxIndex + 1))
            }
        }
    }
}
