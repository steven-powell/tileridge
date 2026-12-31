import { dotnet } from './_framework/dotnet.js'
import { setExports, wireSun, wireSpin, wireGlobe, wireCityLights, wireRealWeather, wireGround, wireBasemap, wireMarkers, wireVectorLayer, wireWorldBuildings, wireTrees, wireRoads, wireWater, wireWeather, wireSky, wireFloodlight, wireBuildingColours, wireFacades, repaintFacades, wireGpu, wireSearch, wirePointerReadout } from './tileridge-page.js'

const runtime = await dotnet.withDiagnosticTracing(false).withApplicationArgumentsFromQuery().create();
const config = runtime.getConfig();

// Hand the page the app's exported methods, so ordinary HTML buttons can drive the map.
const exports = await runtime.getAssemblyExports(config.mainAssemblyName);
setExports(exports);

// And publish them on the window, which is what an embedding page actually needs: a Razor view
// or an MVC page has its own script, not this module, and without a handle it can add a marker
// only by synthesising a click on one of our buttons.
globalThis.tileridge = exports.Program;
wireSun();
wireSpin();
wireGlobe();
wireCityLights();
wireRealWeather();
wireGround();
wireBasemap();
wireMarkers();
wireVectorLayer();
wireBuildingColours();
wireFacades();
wireWorldBuildings();
wireTrees();
wireRoads();
wireWater();
wireWeather()
wireSky();
wireFloodlight();
wireGpu();
wireSearch();
wirePointerReadout();

await runtime.runMain(config.mainAssemblyName, [globalThis.location.href]);
