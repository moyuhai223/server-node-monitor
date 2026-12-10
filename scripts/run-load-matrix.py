"""Run bounded, sequential loopback load scenarios. No external target option exists."""
from pathlib import Path
import argparse,datetime,json,os,signal,subprocess,sys,uuid

ROOT=Path(__file__).resolve().parents[1]
def stop_owned_tree(process):
    if process.poll() is not None:return
    if os.name=='nt':
        subprocess.run(['taskkill','/PID',str(process.pid),'/T','/F'],stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL,check=False)
    else:os.killpg(process.pid,signal.SIGTERM)
    try:process.wait(timeout=10)
    except subprocess.TimeoutExpired:process.kill();process.wait()

def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument('--seconds',type=int,default=70)
    p.add_argument('--output',type=Path,default=ROOT/'artifacts/load-results')
    args=p.parse_args()
    if not 65<=args.seconds<=120:p.error('--seconds must be 65..120 to include a minute flush')
    dll=ROOT/'tools/SNM.LoadBench/bin/Release/net10.0/snm-load-bench.dll'
    if not dll.is_file():p.error('build tools/SNM.LoadBench in Release first')
    run=args.output.resolve()/('matrix-'+datetime.datetime.now(datetime.timezone.utc).strftime('%Y%m%dT%H%M%SZ')+'-'+uuid.uuid4().hex[:8]);run.mkdir(parents=True,exist_ok=False)
    manifest={'sourceCommit':subprocess.check_output(['git','rev-parse','HEAD'],cwd=ROOT,text=True).strip(),'cases':[],'passed':False}
    try:
        for agents,viewers in [(100,1),(100,10),(500,10),(1000,10),(1000,25)]:
            output=run/f'{agents}a-{viewers}v';output.mkdir()
            cmd=['dotnet',str(dll),'--agents',str(agents),'--viewers',str(viewers),'--seconds',str(args.seconds),'--output',str(output)]
            with (output/'stdout.log').open('wb') as log,(output/'stderr.log').open('wb') as err:
                process=subprocess.Popen(cmd,cwd=ROOT,stdout=log,stderr=err,creationflags=subprocess.CREATE_NEW_PROCESS_GROUP if os.name=='nt' else 0,start_new_session=os.name!='nt')
                try:rc=process.wait(timeout=420)
                except BaseException:
                    stop_owned_tree(process)
                    manifest['cases'].append({'agents':agents,'viewers':viewers,'command':cmd,'exit':process.returncode,'interrupted':True})
                    raise
            reports=list(output.glob('*/summary.json'));entry={'agents':agents,'viewers':viewers,'command':cmd,'exit':rc,'stdout':str(output/'stdout.log'),'stderr':str(output/'stderr.log')}
            if len(reports)==1:
                report=json.loads(reports[0].read_text());entry.update(report=str(reports[0]),result=report['result'])
            manifest['cases'].append(entry)
            (run/'matrix.json').write_text(json.dumps(manifest,indent=2),encoding='utf-8')
            print(json.dumps(entry),flush=True)
            if rc or not entry.get('result',{}).get('passed'):return 1
        manifest['passed']=True
        return 0
    finally:
        (run/'matrix.json').write_text(json.dumps(manifest,indent=2),encoding='utf-8')
        print('MATRIX',run/'matrix.json',flush=True)

if __name__=='__main__':sys.exit(main())
