"use strict";

sap.ui.define(["sap/ui/core/mvc/Controller"], function (Controller) {
  "use strict";

  /**
   * @namespace sei.monitor.wc.controller
   */
  const App = Controller.extend("sei.monitor.wc.controller.App", {
    onInit: function _onInit() {
      const comp = this.getOwnerComponent();
      const cls = comp?.getContentDensityClass?.();
      if (cls) {
        this.getView().addStyleClass(cls);
      }
    }
  });
  return App;
});