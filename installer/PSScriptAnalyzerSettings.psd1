@{
    # Write-Host es intencionado: los scripts son interfaz de consola/ventana, no cmdlets reutilizables.
    # ShouldProcess no aplica: son funciones internas de un instalador que ya pide confirmacion en su ventana.
    # PSReviewUnusedParameter: los parametros de Register-ValidacionCampo se usan dentro de cierres (GetNewClosure).
    ExcludeRules = @('PSAvoidUsingWriteHost', 'PSUseShouldProcessForStateChangingFunctions', 'PSReviewUnusedParameter')
}
