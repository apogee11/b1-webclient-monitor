// Arranca Swagger UI sobre el documento OpenAPI del propio servidor (sin CDN, sin conexiones externas).
window.addEventListener("load", function () {
  window.ui = SwaggerUIBundle({
    url: "/api/docs/openapi.json",
    dom_id: "#swagger-ui",
    deepLinking: false,
    docExpansion: "list",
    presets: [SwaggerUIBundle.presets.apis]
  });
});
