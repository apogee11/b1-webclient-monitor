import Controller from "sap/ui/core/mvc/Controller";
import UIComponent from "sap/ui/core/UIComponent";

/**
 * @namespace sei.monitor.wc.controller
 */
export default class App extends Controller {
	public onInit(): void {
		const comp = this.getOwnerComponent() as UIComponent & { getContentDensityClass?: () => string };
		const cls = comp?.getContentDensityClass?.();
		if (cls) {
			this.getView().addStyleClass(cls);
		}
	}
}
