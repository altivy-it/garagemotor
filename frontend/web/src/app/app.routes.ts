import { Routes } from '@angular/router';
import { authGuard, guestGuard, instanceGuard } from './core/guards';
import { AuthComponent } from './features/auth/auth.component';
import { GarageDetailComponent } from './features/garages/garage-detail.component';
import { GarageListComponent } from './features/garages/garage-list.component';
import { InstanceComponent } from './features/instance/instance.component';

export const routes: Routes = [
  { path: '', component: AuthComponent, canActivate: [guestGuard], title: 'GarageMotor' },
  {
    path: 'instancia',
    component: InstanceComponent,
    canActivate: [instanceGuard],
    title: 'Instância · GarageMotor',
  },
  {
    path: 'conta',
    component: AuthComponent,
    canActivate: [authGuard],
    title: 'Conta · GarageMotor',
  },
  {
    path: 'garagens',
    component: GarageListComponent,
    canActivate: [authGuard],
    title: 'Suas garagens · GarageMotor',
  },
  {
    path: 'garagens/:garageId',
    component: GarageDetailComponent,
    canActivate: [authGuard],
    data: { section: 'vehicles' },
    title: 'Garagem · GarageMotor',
  },
  {
    path: 'garagens/:garageId/dados',
    component: GarageDetailComponent,
    canActivate: [authGuard],
    data: { section: 'operations' },
    title: 'Dados da garagem · GarageMotor',
  },
  {
    path: 'garagens/:garageId/membros',
    component: GarageDetailComponent,
    canActivate: [authGuard],
    data: { section: 'members' },
    title: 'Membros · GarageMotor',
  },
  {
    path: 'garagens/:garageId/abastecimentos',
    component: GarageDetailComponent,
    canActivate: [authGuard],
    data: { section: 'fuel' },
    title: 'Abastecimentos · GarageMotor',
  },
  {
    path: 'garagens/:garageId/recargas',
    component: GarageDetailComponent,
    canActivate: [authGuard],
    data: { section: 'charging' },
    title: 'Recargas · GarageMotor',
  },
  {
    path: 'garagens/:garageId/manutencao',
    component: GarageDetailComponent,
    canActivate: [authGuard],
    data: { section: 'maintenance' },
    title: 'Manutenção · GarageMotor',
  },
  {
    path: 'garagens/:garageId/despesas',
    component: GarageDetailComponent,
    canActivate: [authGuard],
    data: { section: 'expenses' },
    title: 'Despesas · GarageMotor',
  },
  {
    path: 'garagens/:garageId/busca',
    component: GarageDetailComponent,
    canActivate: [authGuard],
    data: { section: 'search' },
    title: 'Busca · GarageMotor',
  },
  { path: '**', redirectTo: '' },
];
