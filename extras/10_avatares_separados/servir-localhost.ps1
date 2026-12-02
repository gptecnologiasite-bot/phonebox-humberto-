$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$port = 8767
$python = (Get-Command python -ErrorAction Stop).Source
$proc = Start-Process -FilePath $python -ArgumentList @('-m', 'http.server', $port, '--bind', '127.0.0.1', '--directory', ('"' + $root + '"')) -WindowStyle Hidden -PassThru
"Servidor em http://localhost:$port/dialogo-equipe.html (PID $($proc.Id))"
