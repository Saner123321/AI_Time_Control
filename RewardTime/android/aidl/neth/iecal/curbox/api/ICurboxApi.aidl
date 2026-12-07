// Public Curbox v7 AIDL contract. Method order is part of the Binder ABI.
package neth.iecal.curbox.api;

import neth.iecal.curbox.api.ICurboxListener;

interface ICurboxApi {
    int apiVersion();
    boolean isGranted();
    String execute(String command, in Bundle args);
    String query(String state);
    String list(String kind);
    void addListener(ICurboxListener listener);
    void removeListener(ICurboxListener listener);
}
