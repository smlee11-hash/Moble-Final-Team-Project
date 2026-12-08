"""Make PC-local reference copies for the same physical CAM3 at a new USB index."""
import argparse
import hashlib
import json
from pathlib import Path
import shutil

import numpy as np


def derive_reference(source, target, camera):
    source,target=Path(source),Path(target)
    if source.resolve()==target.resolve() or target.exists():
        raise ValueError('Use a new output file; original references are never overwritten.')
    if type(camera) is not int or camera<0:raise ValueError('Invalid camera index.')
    with np.load(source,allow_pickle=False) as archive:
        arrays={name:archive[name].copy() for name in archive.files}
    metadata=json.loads(str(arrays['metadata'].item()))
    if type(metadata.get('camera')) is not int:raise ValueError('Camera metadata missing.')
    old=metadata['camera']
    metadata['camera']=camera
    arrays['metadata']=np.array(json.dumps(metadata))
    target.parent.mkdir(parents=True,exist_ok=True)
    with target.open('xb') as output:np.savez_compressed(output,**arrays)
    return dict(source=str(source.resolve()),derived=str(target.resolve()),oldCamera=old,camera=camera,
                sourceSha256=hashlib.sha256(source.read_bytes()).hexdigest(),
                derivedSha256=hashlib.sha256(target.read_bytes()).hexdigest())


def main(argv=None):
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--config',type=Path,required=True)
    parser.add_argument('--station-clearance',type=Path,required=True)
    parser.add_argument('--camera',type=int,required=True)
    parser.add_argument('--output',type=Path,required=True)
    parser.add_argument('--same-camera-confirmed',action='store_true',
                        help='operator confirms same USB CAM3, mounting, lens and resolution')
    args=parser.parse_args(argv)
    if not args.same_camera_confirmed:parser.error('Confirm the same physical camera before changing its PC index.')
    if args.output.exists():parser.error('Use a new PC-local output directory.')
    config=json.loads(args.config.read_text(encoding='utf-8-sig'))
    folder=args.config.resolve().parent
    config['stateIdentityConfig']=config.get('stateIdentityConfig',str(args.config.resolve()))
    manifest=[]
    for dock,record in config['pallets'].items():
        source=folder/record['references']
        target=args.output/('references_'+dock+'.npz')
        manifest.append(derive_reference(source,target,args.camera))
        record['references']=str(target.resolve())
        for key in ('profile','checks'):
            if key in record:record[key]=str((folder/record[key]).resolve())
    target=args.output/'station_clearance.npz'
    manifest.append(derive_reference(args.station_clearance,target,args.camera))
    for name in ('r4_wafer_alignment.json','r4_ng_conveyor_teaching.json',
                 'cam3_alignment_marks.json','r4_recovery_empty_pockets.npz'):
        source=folder/name
        if source.is_file():shutil.copy2(source,args.output/name)
    # Paths and hardware identities stay local, never in committed teaching files.
    destination=args.output/'pallets_pc.json'
    destination.write_text(json.dumps(config,indent=2,ensure_ascii=False)+'\n',encoding='utf-8')
    (args.output/'manifest.json').write_text(json.dumps(manifest,indent=2,ensure_ascii=False)+'\n',encoding='utf-8')
    print('Use --field-config "'+str(destination.resolve())+'" --station-clearance "'+str(target.resolve())+'" --camera '+str(args.camera))
    print('Camera index only changed. Live focus/brightness, frame and ROI checks remain active.')


if __name__=='__main__':main()
