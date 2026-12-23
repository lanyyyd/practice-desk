from pathlib import Path
import shutil,os
root=Path(__file__).resolve().parents[1]
dest=root/'dist/PracticeDesk/licenses'
dest.mkdir(parents=True,exist_ok=True)
shutil.copy(root/'docs/RapidOCR-LICENSE.txt',dest)
base=Path(os.environ.get('NUGET_PACKAGES') or Path.home()/'.nuget/packages')
for name in ['microsoft.ml.onnxruntime','microsoft.netcore.app.runtime.win-x64','microsoft.windowsdesktop.app.runtime.win-x64']:
    for p in (base/name).glob('*/*'):
        if p.is_file() and p.name.lower().startswith(('license','thirdparty','third-party')):
            shutil.copy(p,dest/(name+'-'+p.parent.name+'-'+p.name))
