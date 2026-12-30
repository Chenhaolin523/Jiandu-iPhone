"""Exercise the app with the built-in fixture in disposable iOS simulators."""
import argparse, json, os, platform, sqlite3, subprocess, time, plistlib
from pathlib import Path

# Hosted Intel Macs start and draw simulators more slowly.
slow=2.5 if platform.machine()=="x86_64" else 1

def sim(*args, timeout=180):
    print("simctl",args[0],flush=True)
    return subprocess.check_output(["xcrun","simctl",*args],text=True,timeout=timeout*slow).strip()

parser=argparse.ArgumentParser()
parser.add_argument("device",nargs="?",choices=["compact","regular","wide"])
parser.add_argument("--startup-only",action="store_true")
args=parser.parse_args()
device=args.device

out=Path("review")
out.mkdir(exist_ok=True)
rid=os.environ.get("SIMULATOR_RID","iossimulator-arm64")
app=next(Path("JianDu/bin/Release/net10.0-ios",rid).glob("*.app"))
bundle=plistlib.loads((app/"Info.plist").read_bytes())["CFBundleIdentifier"]
runtimes=json.loads(sim("list","runtimes","-j"))["runtimes"]
major=os.environ.get("XCODE_VERSION","").split(".")[0]
ios=max((rt for rt in runtimes if rt["isAvailable"] and "iOS-" in rt["identifier"]
         and (not major or rt["version"].split(".")[0]==major)),
        key=lambda rt: (tuple(map(int,rt["version"].split("."))), len(rt.get("supportedDeviceTypes",[]))))
types={d["name"]:d["identifier"] for d in ios.get("supportedDeviceTypes",[])}
if not types:
    types={d["name"]:d["identifier"] for d in json.loads(sim("list","devicetypes","-j"))["devicetypes"]}
print("runtime",ios["identifier"],list(types),flush=True)
def startup(udid, folder, mode):
    # All fixtures belong to the disposable simulator created in this run.
    for phase in ["fresh", "upgraded"]:
        if phase=="upgraded":
            sim("terminate",udid,bundle)
            db,=folder.parent.rglob("library.sqlite")
            with sqlite3.connect(db) as con:
                assert con.execute("select id from books").fetchall()==[("demo1",)]
                assert not con.execute("select 1 from history").fetchall()
                # Build 7 had the same tables except for the newly added history.
                con.execute("drop table history")
                con.execute("update books set chapter=1,rownum=2,seconds=91,modified=1234 where id='demo1'")
                con.execute("insert into marks values('demo1',1,2,'legacy mark')")
                url="https://legacy.invalid"
                con.execute("insert into sources values(?,?)",(url,json.dumps({
                    "bookSourceUrl":url,"bookSourceName":"Legacy test","searchUrl":"/s?q={{key}}",
                    "ruleSearch":{"bookList":"a","name":"text","bookUrl":"href"},
                    "ruleToc":{"chapterList":"a"},"ruleContent":{"content":"article"}})))
            con.close()
        ready=folder/"startup-ok.txt"
        ready.unlink(missing_ok=True)
        print(sim("launch",udid,bundle,"--startup-review","--"+phase,
                  "-AppleLanguages","(zh-Hans)","-AppleLocale","zh_CN"),flush=True)
        start=time.monotonic()
        while not ready.exists():
            error=folder/"startup-error.txt"
            if error.exists():
                raise RuntimeError(error.read_text())
            if time.monotonic()-start>150*slow:
                raise TimeoutError(phase+" launch")
            time.sleep(.2)
        text=ready.read_text()
        print(phase,text,flush=True)
        (out/f"{mode}-{phase}.txt").write_text(text)
        sim("io",udid,"screenshot",str(out/f"{mode}-{phase}.png"))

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
        if args.startup_only:
            startup(udid,folder,mode)
            continue
        print(sim("launch",udid,bundle,"--layout-review","-AppleLanguages","(zh-Hans)","-AppleLocale","zh_CN"),flush=True)
        for page in ["shelf","reader","speech-start","speech-done","settings","sources","landscape","done"]:
            start=time.time()
            while not (folder/(page+".txt")).exists():
                if (folder/"startup-error.txt").exists():
                    raise RuntimeError((folder/"startup-error.txt").read_text())
                if (folder/"error.txt").exists():
                    raise RuntimeError((folder/"error.txt").read_text())
                if time.time()-start>(140 if page in ("speech-start","speech-done") else 90)*slow:
                    progress=folder/"speech-progress.txt"
                    raise TimeoutError(f"{page}: {progress.read_text() if progress.exists() else 'no speech progress'}")
                time.sleep(.15)
            if page not in ("done","speech-start","speech-done"):
                (out/f"{mode}-{page}.png").write_bytes((folder/(page+".png")).read_bytes())
        if len(set(p.read_bytes() for p in out.glob(mode+"-*.png"))) != 5:
            raise RuntimeError("Duplicate screen captures")
        for page in ["shelf-covers","detail","download","bubble","playing","page-forward"]:
            if (folder/(page+".png")).exists(): (out/f"{mode}-{page}.png").write_bytes((folder/(page+".png")).read_bytes())
        report=name+"\n"+(folder/"done.txt").read_text()
        print(report,flush=True)
        (out/(mode+".txt")).write_text(report)
    except Exception as exc:
        # Preserve any completed visual checks if a later step failed.
        if "folder" in locals():
            for page in ["shelf-covers","detail","download","bubble","playing","page-forward"]:
                shot=folder/(page+".png")
                if shot.exists(): (out/f"{mode}-{page}.png").write_bytes(shot.read_bytes())
        print("FAILED",name,exc,flush=True)
        failed.append(name)
        (out/(mode+"-error.txt")).write_text(str(exc))
        subprocess.run(["xcrun","simctl","io",udid,"screenshot",str(out/(mode+"-error.png"))])
        subprocess.run(["xcrun","simctl","spawn",udid,"log","show","--last","45s","--predicate",'process == "JianDu"',"--style","compact"],stdout=(out/(mode+"-diagnostics.txt")).open("w"))
    finally:
        subprocess.run(["xcrun","simctl","shutdown",udid])
if failed:
    raise SystemExit("Failed: "+str(failed))