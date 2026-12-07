import {readFileSync} from 'node:fs';
import {test} from 'node:test';
import assert from 'node:assert/strict';
const read=name=>readFileSync(new URL('../src/'+name,import.meta.url),'utf8');
test('website readiness cannot terminate browser processes or PDF windows',()=>{
  for(const file of ['Aict.Beta.Service/Browsers.cs','Aict.Beta.Core/BrowserProtectionDiagnostics.cs']){
    const source=read(file);
    assert.doesNotMatch(source,/\b(?:Terminator|TerminateProcess|CloseLostBrowsers|CloseMainWindow|EnforceAsync)\b|\.Kill\s*\(/,file);
  }
});
test('the service keeps process termination exclusively in explicit application enforcement',()=>{
  const source=read('Aict.Beta.Service/BetaService.cs');
  assert.equal((source.match(/new Terminator\(/g)||[]).length,1);
  assert.match(source,/appWorker=RunApps\(authority,terminator\)/);
  assert.match(source,/terminator\.EnforceAsync\(desired\.Apps,stop\.Token\)/);
  assert.match(source,/browsers\.Reconcile\(desired\.Web,desired\.NetworkReady,desired\.NetworkReasons\)/);
  assert.match(source,/browsers\.ObserveProtection\(desired\.Web,desired\.NetworkReady,desired\.NetworkReasons,clock\.AwakeMilliseconds\)/);
});
