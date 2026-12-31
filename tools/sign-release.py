"""Signs the release, so that installed copies accept it (see src/Cleaner.Desk/Updates.cs). Called by tools/pack.sh.
The key is the one that signs the rule pack. It is checked against the public key the app carries."""
import base64, hashlib, json, pathlib, subprocess, sys, tempfile

releases, key, public, openssl = sys.argv[1:5]
feed = pathlib.Path(releases) / "releases.win.json"
data = json.loads(feed.read_text(encoding="utf-8-sig"))
signed = 0
with tempfile.TemporaryDirectory() as work:
    work = pathlib.Path(work)
    for asset in data["Assets"]:
        if asset["Type"] != "Full":
            continue
        sha = hashlib.sha256((pathlib.Path(releases) / asset["FileName"]).read_bytes()).hexdigest().upper()
        if sha != asset["SHA256"].upper():
            sys.exit("The feed does not describe the package")
        message = work / "message"
        message.write_bytes(f"Unhaunt update\n{asset['Version']}\n{sha}\n".encode())
        signature = work / "signature"
        subprocess.run([openssl, "dgst", "-sha256", "-sign", key, "-out", str(signature), str(message)], check=True)
        pem = work / "public.pem"
        subprocess.run([openssl, "pkey", "-pubin", "-inform", "DER", "-in", public, "-out", str(pem)], check=True)
        check = subprocess.run([openssl, "dgst", "-sha256", "-verify", str(pem), "-signature", str(signature), str(message)], capture_output=True)
        if check.returncode:
            sys.exit("This key is not the one whose public half the app carries, so no copy would accept the release")
        asset["NotesMarkdown"] = "unhaunt-signature:" + base64.b64encode(signature.read_bytes()).decode()
        signed += 1
if signed != 1:
    sys.exit(f"Expected one full package, found {signed}")
feed.write_text(json.dumps(data, separators=(",", ":")), encoding="utf-8")
print(f"Signed {signed} package")
