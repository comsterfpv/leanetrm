import type {VolSurfaceResult} from './vol-surface-view.js';

// The term structure of a stored surface: each expiry's fitted smile at the money. The level and parameters are the fit's own
// stored values (or backend-computed atTheMoneyVolatility for total-variance parameterizations like Raw SVI), shown as they are;
// an expiry that is not fitted has none, and nothing is interpolated across it.

export type SviParameters={a:string;b:string;rho:string;m:string;sigma:string};

/** One expiry of the term structure: its fitted ATM level and model parameters, or why it has none. */
export type TermPoint={expiryAt:string;status:string;level:string|null;slope:string|null;curvature:string|null;points:number;rmsResidual:string|null;svi?:SviParameters};

/** One point per expiry, in the surface's order. */
export function termPoints(surface:VolSurfaceResult):TermPoint[]{
 return surface.expiries.map(expiry=>{
  const fitted=expiry.status==='fitted';
  if(fitted&&!expiry.parameters)throw Error('The surface fits an expiry without stating its parameters.');
  if(!fitted)return {expiryAt:expiry.expiryAt,status:expiry.status,level:null,slope:null,curvature:null,points:expiry.points,rmsResidual:expiry.rmsResidual};
  const params=expiry.parameters!;
  if(surface.modelId==='smile_svi_raw_v1'||params.rho!=null){
   if(params.a==null||params.b==null||params.rho==null||params.m==null||params.sigma==null)
    throw Error('The Raw SVI surface fits an expiry without stating all Raw SVI parameters.');
   if(expiry.atTheMoneyVolatility==null)
    throw Error('The Raw SVI surface fits an expiry without stating its backend at-the-money volatility.');
   return {
    expiryAt:expiry.expiryAt,status:expiry.status,level:expiry.atTheMoneyVolatility,slope:null,curvature:null,
    points:expiry.points,rmsResidual:expiry.rmsResidual,
    svi:{a:params.a,b:params.b,rho:params.rho,m:params.m,sigma:params.sigma},
   };
  }
  return {
   expiryAt:expiry.expiryAt,status:expiry.status,level:expiry.atTheMoneyVolatility??params.a,
   slope:params.b,curvature:params.c??null,points:expiry.points,rmsResidual:expiry.rmsResidual,
  };
 });
}
