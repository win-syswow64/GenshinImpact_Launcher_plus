"""Download an immutable Microsoft runtime URL in validated HTTP byte ranges."""
import argparse
import concurrent.futures
import pathlib
import subprocess

parser = argparse.ArgumentParser()
parser.add_argument('--url', required=True)
parser.add_argument('--size', type=int, required=True)
parser.add_argument('--output', type=pathlib.Path, required=True)
args = parser.parse_args()
parts = args.output.parent / (args.output.name + '.parts')
parts.mkdir(parents=True, exist_ok=True)
chunk_size = 4 * 1024 * 1024
count = (args.size + chunk_size - 1) // chunk_size

def download(index):
    start = index * chunk_size
    end = min(args.size - 1, start + chunk_size - 1)
    expected = end - start + 1
    part = parts / f'{index:04d}.part'
    # Keep already validated byte prefixes across connection timeouts. Short range
    # requests avoid losing an entire 4 MiB part on a slow connection.
    failures = 0
    while (part.stat().st_size if part.exists() else 0) < expected:
        have = part.stat().st_size if part.exists() else 0
        request_start = start + have
        request_end = min(end, request_start + 1024 * 1024 - 1)
        remaining = request_end - request_start + 1
        temporary_part = parts / f'{index:04d}.range'
        result = subprocess.run([
            'curl.exe', '--silent', '--show-error', '--fail',
            '--connect-timeout', '20', '--max-time', '60', '--max-filesize', str(remaining),
            '--range', f'{request_start}-{request_end}', '--output', str(temporary_part),
            '--write-out', '%{http_code}', args.url,
        ], capture_output=True, text=True)
        received = temporary_part.stat().st_size if temporary_part.exists() else 0
        if result.stdout.strip() == '206' and 0 < received <= remaining and result.returncode in (0, 28):
            with part.open('ab') as target, temporary_part.open('rb') as source:
                target.write(source.read())
            failures = 0
        else:
            failures += 1
            if failures >= 4:
                raise RuntimeError(f'Range {index} failed: {result.stdout} {result.stderr}')
    if part.stat().st_size != expected:
        raise RuntimeError(f'Range {index} length mismatch')
    return index

with concurrent.futures.ThreadPoolExecutor(max_workers=16) as pool:
    done = 0
    for future in concurrent.futures.as_completed([pool.submit(download, i) for i in range(count)]):
        future.result()
        done += 1
        if done % 8 == 0 or done == count:
            print(f'Validated runtime ranges: {done}/{count}', flush=True)

temporary = args.output.with_suffix('.download')
with temporary.open('wb') as target:
    for index in range(count):
        with (parts / f'{index:04d}.part').open('rb') as source:
            while data := source.read(1024 * 1024):
                target.write(data)
if temporary.stat().st_size != args.size:
    raise RuntimeError('Final runtime length mismatch')
temporary.replace(args.output)
print(f'Runtime downloaded: {args.output.name} ({args.size} bytes)', flush=True)
