<#
Запускает часть тестов проекта, чтобы на GitHub части шли одновременно на разных машинах.
Список берётся у самой сборки, поэтому новый тест не может остаться без проверки.
#>
param([Parameter(Mandatory)][string]$Project, [int]$Part = 1, [int]$Of = 1, [string]$Configuration = 'Release')
$ErrorActionPreference = 'Stop'

$listed = dotnet test $Project -c $Configuration --no-build --list-tests
if ($LASTEXITCODE -ne 0) { throw 'Cannot list tests' }
# У проверок с параметрами в списке есть значения, а запускаются они вместе.
[string[]]$all = $listed | Where-Object { $_ -match '^\s+(SnowDepot\.Tests\.[\w.]+)' } | ForEach-Object { $Matches[1] } | Sort-Object -Unique
[string[]]$mine = for ($i = $Part - 1; $i -lt $all.Count; $i += $Of) { $all[$i] }
if (!$mine) { throw 'No tests found' }
"Part $Part of ${Of}: $($mine.Count) of $($all.Count) test methods"

$filter = ($mine | ForEach-Object { "FullyQualifiedName=$_" }) -join '|'
dotnet test $Project -c $Configuration --no-build --filter $filter --logger 'console;verbosity=normal'
exit $LASTEXITCODE
