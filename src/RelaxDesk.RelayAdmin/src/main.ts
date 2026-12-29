import { provideZonelessChangeDetection } from '@angular/core';
import { bootstrapApplication } from '@angular/platform-browser';
import { provideHttpClient } from '@angular/common/http';
import { AdminComponent } from './admin';

bootstrapApplication(AdminComponent, { providers: [provideZonelessChangeDetection(), provideHttpClient()] })
  .catch(error => console.error('管理后台启动失败', error));
