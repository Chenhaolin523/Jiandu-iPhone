"""Exercise the app with the built-in fixture in disposable iOS simulators."""
import argparse, json, subprocess, time, plistlib
from pathlib import Path

def sim(*args, timeout=180):
    print("simctl",args[0],flush=True)
    return subprocess.check_output(["xcrun","simctl",*args],text=True,timeout=timeout).strip()

parser=argparse.ArgumentParser()
parser.add_argument("device",nargs="?",choices=["compact","regular","wide"])
device=parser.parse_args().device

out=Path("review")
out.mkdir(exist_ok=True)
app=next(Path("JianDu/bin/Release/net10.0-ios/iossimulator-arm64").glob("*.app"))
bundle=plistlib.loads((app/"Info.plist").read_bytes())["CFBundleIdentifier"]
runtimes=json.loads(sim("list","runtimes","-j"))["runtimes"]
ios=max((rt for rt in runtimes if rt["isAvailable"] and "iOS-" in rt["identifier"]),
        key=lambda rt: (tuple(map(int,rt["version"].split("."))), len(rt.get("supportedDeviceTypes",[]))))
types={d["name"]:d["identifier"] for d in ios.get("supportedDeviceTypes",[])}
if not types:
    types={d["name"]:d["identifier"] for d in json.loads(sim("list","devicetypes","-j"))["devicetypes"]}
print("runtime",ios["identifier"],list(types),flush=True)
failed=[]
for preferred,size,mode in [
    (["iPhone SE (3rd generation)","iPhone 13 mini","iPhone 16e","iPhone 17e"],"accessibility-extra-extra-extra-large","compact"),
    (["iPhone 16","iPhone 17","iPhone 18","iPhone 15"],"large","regular"),
    (["iPhone 17 Pro Max","iPhone 18 Pro Max","iPhone 16 Pro Max","iPhone 15 Pro Max"],"accessibility-extra-large","wide")]:
    if device and mode!=device: continue
    name=next(n for n in preferred if n in types)
    udid=sim("create","Review-"+mode,types[name],ios["identifier"])
    try:
        print(name,size,flush=True)
        sim("boot",udid)
        sim("bootstatus",udid,"-b",timeout=480)
        if mode!="regular":
            sim("ui",udid,"content_size",size,timeout=420)
            sim("ui",udid,"appearance","dark" if mode=="wide" else "light",timeout=300)
        sim("install",udid,str(app))
        folder=Path(sim("get_app_container",udid,bundle,"data"))/"Documents"
        print(sim("launch",udid,bundle,"--layout-review","-AppleLanguages","(zh-Hans)","-AppleLocale","zh_CN"),flush=True)
        for page in ["shelf","reader","speech-start","speech-done","settings","sources","landscape","done"]:
            start=time.time()
            while not (folder/(page+".txt")).exists():
                if (folder/"startup-error.txt").exists():
                    raise RuntimeError((folder/"startup-error.txt").read_text())
                if (folder/"error.txt").exists():
                    raise RuntimeError((folder/"error.txt").read_text())
                if time.time()-start>(140 if page in ("speech-start","speech-done") else 90):
                    progress=folder/"speech-progress.txt"
                    raise TimeoutError(f"{page}: {progress.read_text() if progress.exists() else 'no speech progress'}")
                time.sleep(.15)
            if page not in ("done","speech-start","speech-done"):
                (out/f"{mode}-{page}.png").write_bytes((folder/(page+".png")).read_bytes())
        if len(set(p.read_bytes() for p in out.glob(mode+"-*.png"))) != 5:
            raise RuntimeError("Duplicate screen captures")
        report=name+"\n"+(folder/"done.txt").read_text()
        print(report,flush=True)
        (out/(mode+".txt")).write_text(report)
    except Exception as exc:
        print("FAILED",name,exc,flush=True)
        failed.append(name)
        (out/(mode+"-error.txt")).write_text(str(exc))
        subprocess.run(["xcrun","simctl","io",udid,"screenshot",str(out/(mode+"-error.png"))])
        subprocess.run(["xcrun","simctl","spawn",udid,"log","show","--last","45s","--predicate",'process == "JianDu"',"--style","compact"],stdout=(out/(mode+"-diagnostics.txt")).open("w"))
    finally:
        subprocess.run(["xcrun","simctl","shutdown",udid])
if failed:
    raise SystemExit("Failed: "+str(failed))