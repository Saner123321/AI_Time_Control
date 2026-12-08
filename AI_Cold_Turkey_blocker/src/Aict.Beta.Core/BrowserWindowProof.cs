namespace Aict.Beta;

public sealed class BrowserWindowProof {
    nint confirmedWindow;
    string? confirmedProfile;

    // A native host connection can retain focus only for the same root window
    // it previously saw focused in the extension. No handle crosses the pipe.
    public bool Observe(string profile,nint ownedWindow,bool extensionFocused){
        if(ownedWindow!=confirmedWindow||profile!=confirmedProfile){
            confirmedWindow=0;
            confirmedProfile=null;
        }
        if(ownedWindow==0)return false;
        if(extensionFocused){
            confirmedWindow=ownedWindow;
            confirmedProfile=profile;
        }
        return confirmedWindow!=0;
    }
}
