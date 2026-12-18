# SRCH_01 check: runs the three search procedures with real values taken from the database and says whether the
# row comes back. Prints PASS / FAIL and counts only, never names, CNICs or emails.
# Usage: powershell -File SRCH_01_check.ps1 [path to appsettings.json]   (SAC400 only)
param([string]$Settings = "$PSScriptRoot\..\..\WorkNest.API\appsettings.Development.json")

$j = Get-Content $Settings -Raw | ConvertFrom-Json
$cs = ($j.ConnectionStrings.PSObject.Properties | Select-Object -First 1).Value -replace '(?i)connect retry (count|interval)=\d+;?', ''
if ($cs -notmatch '(?i)(Database|Initial Catalog)=SAC400(;|$)') { throw 'SRCH_01_check runs on SAC400 only.' }
$conn = New-Object System.Data.SqlClient.SqlConnection $cs
$conn.Open()

function Get-Rows([string]$sql) {
    $cmd = $conn.CreateCommand(); $cmd.CommandText = $sql
    $t = New-Object System.Data.DataTable; $t.Load($cmd.ExecuteReader()); return , $t
}
function Invoke-Search([string]$proc, [string]$search, [string]$idColumn, [hashtable]$extra = @{}) {
    $cmd = $conn.CreateCommand(); $cmd.CommandType = 'StoredProcedure'; $cmd.CommandText = $proc
    [void]$cmd.Parameters.AddWithValue('@Page', 1); [void]$cmd.Parameters.AddWithValue('@Limit', 1000)
    [void]$cmd.Parameters.AddWithValue('@Search', $search)
    foreach ($k in $extra.Keys) { [void]$cmd.Parameters.AddWithValue($k, $extra[$k]) }
    $ids = New-Object System.Collections.Generic.HashSet[int]
    $r = $cmd.ExecuteReader(); while ($r.Read()) { [void]$ids.Add([int]$r[$idColumn]) }; $r.Close()
    return , $ids
}
$results = New-Object System.Collections.Generic.List[object]
function Test-Case([string]$name, [int]$want, $ids) {
    $results.Add([pscustomobject]@{ Check = $name; Result = $(if ($ids.Contains($want)) { 'PASS' } else { 'FAIL' }); RowsBack = $ids.Count })
}

# KYC: full name (first + last) and CNIC typed without dashes
$kyc = @{ '@IncludeAll' = $true }
$c = Get-Rows "SELECT TOP 1 Id, LTRIM(RTRIM(FirstName)) + ' ' + LTRIM(RTRIM(LastName)) AS FullName FROM dbo.WN_Customers WHERE LTRIM(RTRIM(ISNULL(FirstName,''))) <> '' AND LTRIM(RTRIM(ISNULL(LastName,''))) <> '' AND FirstName NOT LIKE '% %' ORDER BY Id DESC"
if ($c.Rows.Count) { Test-Case 'KYC: full name' $c.Rows[0].Id (Invoke-Search 'dbo.WN_Customers_GetKycList' $c.Rows[0].FullName 'Id' $kyc)
                     Test-Case 'KYC: full name with trailing space' $c.Rows[0].Id (Invoke-Search 'dbo.WN_Customers_GetKycList' ($c.Rows[0].FullName + ' ') 'Id' $kyc) }
$c = Get-Rows "SELECT TOP 1 Id, REPLACE(CnicOrPassport, '-', '') AS Cnic FROM dbo.WN_Customers WHERE CnicOrPassport LIKE '%-%' ORDER BY Id DESC"
if ($c.Rows.Count) { Test-Case 'KYC: CNIC without dashes' $c.Rows[0].Id (Invoke-Search 'dbo.WN_Customers_GetKycList' $c.Rows[0].Cnic 'Id' $kyc) }
$c = Get-Rows "SELECT TOP 1 Id, CnicOrPassport AS Cnic FROM dbo.WN_Customers WHERE LTRIM(RTRIM(ISNULL(CnicOrPassport,''))) <> '' ORDER BY Id DESC"
if ($c.Rows.Count) { Test-Case 'KYC: CNIC as stored' $c.Rows[0].Id (Invoke-Search 'dbo.WN_Customers_GetKycList' $c.Rows[0].Cnic 'Id' $kyc) }
$c = Get-Rows "SELECT TOP 1 Id, Code FROM dbo.WN_Customers WHERE ISNULL(Code,'') <> '' ORDER BY Id DESC"
if ($c.Rows.Count) { Test-Case 'KYC: customer code (unchanged)' $c.Rows[0].Id (Invoke-Search 'dbo.WN_Customers_GetKycList' $c.Rows[0].Code 'Id' $kyc) }

# Bookings: company, customer code, booking number, both procedures
$b = Get-Rows "SELECT TOP 1 BookingId, CustomerCompany, CustomerCode FROM dbo.WN_vw_BookingSummary WHERE ISNULL(CustomerCompany,'') <> '' AND ISNULL(CustomerCode,'') <> '' ORDER BY BookingId DESC"
if ($b.Rows.Count) {
    $row = $b.Rows[0]
    foreach ($p in 'dbo.WN_Bookings_GetList', 'dbo.WN_Bookings_GetListFiltered') {
        $short = $p.Replace('dbo.WN_Bookings_', '')
        Test-Case "$($short): company" $row.BookingId (Invoke-Search $p $row.CustomerCompany 'BookingId')
        Test-Case "$($short): customer code" $row.BookingId (Invoke-Search $p $row.CustomerCode 'BookingId')
        Test-Case "$($short): booking number" $row.BookingId (Invoke-Search $p ([string]$row.BookingId) 'BookingId')
        Test-Case "$($short): #booking number" $row.BookingId (Invoke-Search $p ('#' + $row.BookingId) 'BookingId')
    }
}
# No search still lists everything (unchanged)
$all = (Get-Rows "SELECT COUNT(*) AS N FROM dbo.WN_vw_BookingSummary").Rows[0].N
$none = Invoke-Search 'dbo.WN_Bookings_GetList' '' 'BookingId'
$results.Add([pscustomobject]@{ Check = 'GetList: empty search lists all'; Result = $(if ($none.Count -eq [Math]::Min($all, 1000)) { 'PASS' } else { 'FAIL' }); RowsBack = $none.Count })

$conn.Close()
$results | Format-Table -AutoSize
"{0} of {1} passed" -f @($results | Where-Object Result -eq 'PASS').Count, $results.Count
