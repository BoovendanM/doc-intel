# Set your Google ID token (e.g. from the UI sessionStorage 'docintel_google_id_token' or Google OAuth playground)
$token = $env:DOCINTEL_GOOGLE_ID_TOKEN

# Health (public)
curl.exe http://localhost:5151/health
curl.exe http://localhost:5151/health/live

# Auth config (public) & profile (protected)
curl.exe http://localhost:5151/api/auth/config
curl.exe -H "Authorization: Bearer $token" http://localhost:5151/api/auth/me

# Ingest (protected)
curl.exe -X POST http://localhost:5151/api/ingest -H "Authorization: Bearer $token" -F "file=@sample.txt;type=text/plain"

# List stored documents for the authenticated user (protected)
curl.exe -H "Authorization: Bearer $token" http://localhost:5151/api/documents

# Ask (protected; JSON is piped in so quotes survive in PowerShell 5.1 and 7)
'{"question":"How much is the home office allowance?"}' | curl.exe -X POST http://localhost:5151/api/ask -H "Authorization: Bearer $token" -H "Content-Type: application/json" --data-binary "@-"